using System.Security.Cryptography;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HardwareBridge.CscLaunchProbe;

internal static class Program
{
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            return args.Length > 0 && args[0] == "--bind-hls-request"
                ? BindHlsRequest(args[1..], cancellation.Token)
                : CoreHlsCaptureEngineV1.RunCscCapture(args, cancellation.Token);
        }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }

    private static int BindHlsRequest(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            var options = ParseOptions(args);
            byte[] cscLog = ReadBounded(options["--csc-log"], 4 * 1024 * 1024);
            byte[] targetReceipt = ReadBounded(options["--target-input-receipt"], 2 * 1024 * 1024);
            byte[] response = ReadBounded(options["--response-snapshot"], 2 * 1024 * 1024);
            byte[] capture = ReadBounded(options["--evaluated-project-capture"], CoreCSharpHlsRequestV2.MaxRequestBytes);
            byte[] semanticBytes = ReadBounded(options["--semantic-context"], 32 * 1024 * 1024);
            var json = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                AllowDuplicateProperties = false,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                MaxDepth = 32
            };
            CoreHlsRequestInputV2 semantic = JsonSerializer.Deserialize<CoreHlsRequestInputV2>(semanticBytes, json)
                ?? throw new InvalidDataException("Semantic context is empty.");
            using var engine = new CoreHlsCaptureEngineV1();
            CoreHlsCaptureBindingReceiptV1 receipt;
            byte[] requestBytes;
            string requestSha256;
            CoreHlsCaptureRunV1 run;
            HardwareBridgeCscFileIoObservationResultV2? observation = null;
            if (options.TryGetValue("--observation", out string? observationPath))
            {
                var pins = JsonSerializer.Deserialize<HardwareBridgeCscFileIoExpectedPinsV2>(
                    ReadBounded(options["--observation-pins"], 1024 * 1024), json)
                    ?? throw new InvalidDataException("Observation pins are empty.");
                var bound = engine.CaptureAndBindWithObservation(cscLog, options["--csc-log-sha256"],
                    targetReceipt, response, capture, options["--capture-sha256"], semantic,
                    ReadBounded(observationPath, HardwareBridgeCscFileIoObservationV2Reader.MaximumReceiptBytes),
                    pins, cancellationToken);
                observation = bound.Observation;
                var request = bound.Request;
                if (options.TryGetValue("--transition", out string? observedTransitionPath))
                {
                    var transition = JsonSerializer.Deserialize<CoreHlsTransitionV1>(
                        ReadBounded(observedTransitionPath, 256 * 1024), json)
                        ?? throw new InvalidDataException("Transition contract is empty.");
                    var transitioned = request.WithTransition(transition);
                    receipt = transitioned.CreateCaptureBindingReceipt();
                    requestBytes = transitioned.RequestBytes;
                    requestSha256 = transitioned.RequestSha256;
                    run = transitioned.Run;
                }
                else
                {
                    receipt = request.CreateCaptureBindingReceipt();
                    requestBytes = request.RequestBytes;
                    requestSha256 = request.RequestSha256;
                    run = request.Run;
                }
            }
            else if (options.TryGetValue("--transition", out string? transitionPath))
            {
                byte[] transitionBytes = ReadBounded(transitionPath, 256 * 1024);
                var transition = JsonSerializer.Deserialize<CoreHlsTransitionV1>(transitionBytes, json)
                    ?? throw new InvalidDataException("Transition contract is empty.");
                var bound = engine.CaptureAndBindTransition(cscLog, options["--csc-log-sha256"],
                    targetReceipt, response, capture, options["--capture-sha256"], semantic, transition,
                    cancellationToken);
                receipt = bound.CreateCaptureBindingReceipt();
                requestBytes = bound.RequestBytes;
                requestSha256 = bound.RequestSha256;
                run = bound.Run;
            }
            else
            {
                var bound = engine.CaptureAndBindWithResponse(cscLog, options["--csc-log-sha256"],
                    targetReceipt, response, capture, options["--capture-sha256"], semantic, cancellationToken);
                receipt = bound.CreateCaptureBindingReceipt();
                requestBytes = bound.RequestBytes;
                requestSha256 = bound.RequestSha256;
                run = bound.Run;
            }

            byte[] receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
            });
            cancellationToken.ThrowIfCancellationRequested();
            PublishPair(options["--request-output"], requestBytes, options["--capture-receipt"], receiptBytes);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "Bound", runId = run.RunId, requestSha256,
                diagnosticObservation = observation is null ? null : new
                {
                    requestSha256,
                    scope = "ResponseAndExplicitSourceGeneratorInputs",
                    metadataReferenceCountOutsideScope = semantic.MetadataReferences.Count,
                    analyzerDependencyCountOutsideScope = semantic.GeneratorInputs?.AnalyzerDependencies?.Count ?? 0,
                    semanticConsumption = "NotEstablished",
                    observation
                },
                captureReceiptSha256 = Convert.ToHexStringLower(SHA256.HashData(receiptBytes)),
                captureReceipt = Path.GetFullPath(options["--capture-receipt"]),
                request = Path.GetFullPath(options["--request-output"])
            }, json));
            engine.Release(run);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or KeyNotFoundException or OperationCanceledException or
            NotSupportedException or OverflowException or InvalidOperationException or FormatException)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "Refused", message = ex.Message }));
            return ex is OperationCanceledException ? 130 : 2;
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        string[] required = ["--csc-log", "--csc-log-sha256", "--target-input-receipt",
            "--response-snapshot", "--evaluated-project-capture", "--capture-sha256",
            "--semantic-context", "--request-output", "--capture-receipt"];
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal) ||
                !parsed.TryAdd(args[i], args[i + 1]))
                throw new InvalidDataException("Malformed or repeated bind option.");
        }
        if (required.Any(key => !parsed.ContainsKey(key)) ||
            parsed.ContainsKey("--observation") != parsed.ContainsKey("--observation-pins") ||
            parsed.Keys.Any(key => !required.Contains(key, StringComparer.Ordinal) &&
                key is not ("--transition" or "--observation" or "--observation-pins")))
            throw new InvalidDataException("Required bind options are missing or an unknown option was supplied.");
        return parsed;
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximum)
            throw new InvalidDataException("A bound input file is empty or exceeds its size limit.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Input file changed while being read.");
        return bytes;
    }

    private static void PublishPair(string requestPath, byte[] request, string receiptPath, byte[] receipt)
    {
        requestPath = Path.GetFullPath(requestPath);
        receiptPath = Path.GetFullPath(receiptPath);
        if (string.Equals(requestPath, receiptPath, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            File.Exists(requestPath) || File.Exists(receiptPath))
            throw new InvalidDataException("Expected two distinct new output files.");
        // Publish the request last. A reader must never see a partially written request.
        string? stagedRequest = null, stagedReceipt = null;
        try
        {
            Stage(requestPath, request, ref stagedRequest);
            Stage(receiptPath, receipt, ref stagedReceipt);
            File.Move(stagedReceipt!, receiptPath, overwrite: false);
            stagedReceipt = null;
            File.Move(stagedRequest!, requestPath, overwrite: false);
            stagedRequest = null;
        }
        finally
        {
            if (stagedRequest is not null) File.Delete(stagedRequest);
            if (stagedReceipt is not null) File.Delete(stagedReceipt);
        }

        static void Stage(string path, byte[] bytes, ref string? owned)
        {
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            owned = temp;
            stream.Write(bytes);
            stream.Flush(true);
        }
    }
}
