using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CircuitWeave.Backend;
using CircuitWeave.Backend.Circt;
using CircuitWeave.Contracts;
using CircuitWeave.HWIR;
using CircuitWeave.Visualization;
using CircuitWeave.Visualization.Export;

bool staged = OperatingSystem.IsLinux() && args.Length == 1 && args[0] == "--staged-add";
const string artifactsRoot = @"C:\Users\Yuriy\Desktop\CircuitWeave-main\artifacts\8080";
if (!staged && (args.Length is not (2 or 3) || args.Any(x => !Path.IsPathFullyQualified(x))))
    throw new ArgumentException("Usage: <absolute-add-behavior-projection.json> <new-absolute-output-directory> [absolute-draft-export-manifest.json]");
string projectionPath = staged ? "/input/add-behavior-projection.json" : Path.GetFullPath(args[0]);
string outputDirectory = staged ? "/output/result" : Path.GetFullPath(args[1]);
if (!staged)
{
    string allowedPrefix = Path.GetFullPath(artifactsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!projectionPath.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase) ||
        !outputDirectory.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Projection input and outputs must remain under artifacts/8080.");
}
if (!File.Exists(projectionPath)) throw new FileNotFoundException("ADD behavior projection is missing.", projectionPath);
foreach (string candidate in new[] { projectionPath, outputDirectory })
    for (DirectoryInfo? current = new(Path.GetDirectoryName(candidate)!); current is not null; current = current.Parent)
        if (Directory.Exists(current.FullName) && (current.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked input/output path refused: " + current.FullName);
if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
    throw new IOException("Existing output path refused: " + outputDirectory);

using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(projectionPath));
JsonElement root = document.RootElement;
if (root.GetProperty("schema").GetString() != "hardwarebridge.intel8080.add-hwir/v1")
    throw new InvalidDataException("Unsupported ADD projection schema.");
var expectedEquations = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["sum9"] = "zero_extend_1(A) + zero_extend_1(operand)",
    ["result8"] = "sum9[7:0]"
};
foreach (JsonElement equation in root.GetProperty("equations").EnumerateArray())
{
    string? name = equation.GetProperty("Name").GetString();
    if (name is not null && expectedEquations.TryGetValue(name, out string? formula) &&
        equation.GetProperty("Formula").GetString() != formula)
        throw new InvalidDataException("ADD sum formula changed; refusing the CircuitWeave slice.");
}
if (root.GetProperty("equations").EnumerateArray().Count(e => e.GetProperty("Name").GetString() == "sum9") != 1 ||
    root.GetProperty("equations").EnumerateArray().Count(e => e.GetProperty("Name").GetString() == "result8") != 1)
    throw new InvalidDataException("ADD sum equations are missing or duplicated.");

JsonElement addTrace = root.GetProperty("sourceTrace").EnumerateArray()
    .Single(e => e.GetProperty("symbol").GetString() == "ADD");
var expectedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["Ops.cs"] = "b8ec21f18890df180b9c9cbddb54f6bff48cbf0f47759156ef04463c1414b44a",
    ["Flags.cs"] = "1074eb1636b4ed44bd55689516ad3cc1b00c7b18f106ef7acfff55d33f7239fd",
    ["Utils.cs"] = "1f8e84a067973e2629bf33d8ae128984a25ade69bab9c21fec1e0b114caf77b6"
};
var checkedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
foreach (JsonElement trace in root.GetProperty("sourceTrace").EnumerateArray())
{
    string declaredPath = trace.GetProperty("file").GetString() ?? throw new InvalidDataException("Missing source path.");
    string path = staged ? Path.Combine("/input/sources", Path.GetFileName(declaredPath.Replace('\\', '/'))) : declaredPath;
    string declared = trace.GetProperty("sha256").GetString() ?? throw new InvalidDataException("Missing source digest.");
    string name = Path.GetFileName(path);
    if (!Path.IsPathFullyQualified(path) || !expectedSources.TryGetValue(name, out string? expected) ||
        !string.Equals(expected, declared, StringComparison.OrdinalIgnoreCase) ||
        checkedSources.TryGetValue(name, out string? prior) && !string.Equals(prior, path, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("ADD source trace is not the reviewed source set.");
    if (!checkedSources.ContainsKey(name))
    {
        if (!File.Exists(path) || !string.Equals(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ADD source trace differs from reviewed bytes.");
        checkedSources.Add(name, path);
    }
}
if (checkedSources.Count != expectedSources.Count)
    throw new InvalidDataException("ADD source trace is incomplete.");
DraftInputSnapshot? draft = staged ? DraftInputSnapshot.Read("/input/draft/export-manifest.json", checkedSources)
    : args.Length == 3 ? DraftInputSnapshot.Read(args[2], checkedSources) : null;
string sourceFile = staged ? checkedSources["Ops.cs"] : addTrace.GetProperty("file").GetString()!;
string sourceSha = addTrace.GetProperty("sha256").GetString()!;
int sourceLine = addTrace.GetProperty("startLine").GetInt32();
if (!File.Exists(sourceFile) || sourceLine < 1 || !StringComparer.Ordinal.Equals(
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourceFile))).ToLowerInvariant(), sourceSha))
    throw new InvalidDataException("The source-bound ADD file no longer matches the projection hash.");

// The source folder has no Git metadata. A zero commit is a deliberate sentinel,
// not a claimed VCS revision; exact content identity remains sourceSha.
var origin = new HwSourceOrigin(
    "unversioned-local-source-snapshot", new string('0', 40), sourceFile, "emu8080.Core",
    "Ops", "ADD", sourceSha, HwSourceRole.Primary, sourceLine, 1);
var bit8 = new HwBitVectorType(8, HwSignedness.Unsigned, false);
var bit9 = new HwBitVectorType(9, HwSignedness.Unsigned, false);
var ports = new HwPortContract[]
{
    new("A", HwPortDirection.Input, bit8),
    new("operand", HwPortDirection.Input, bit8),
    new("sum9_out", HwPortDirection.Output, bit9)
};
var nodes = new HwNode[]
{
    new HwOperationNode("a9", "zext", ["A"], bit9, HwOverflowMode.Wrap, HwFaultSemantics.None, origin),
    new HwOperationNode("operand9", "zext", ["operand"], bit9, HwOverflowMode.Wrap, HwFaultSemantics.None, origin),
    new HwOperationNode("sum9", "add", ["a9", "operand9"], bit9, HwOverflowMode.Wrap, HwFaultSemantics.None, origin),
    new HwOutputDriveNode("drive_sum9", "sum9_out", "sum9", origin)
};
var contract = new HwHardwareContract("intel8080.ops.add.widened-sum",
    HwModuleKind.Combinational, ports, new HwTimingContract(0, 1),
    Overflow: HwOverflowMode.Wrap, Faults: HwFaultSemantics.None);
var module = new HwModule("add_sum9", "add_sum9", ports, nodes, [], contract, origin);
var design = new HwDesign("hwir/v0.1", "add_sum9", [module],
    new HwToolchainIdentity("11.0.100", "15.0", "hwp-scalar-v1", "circt-cli"), []);
var validation = new ScalarCombinationalHardwareIrValidator().Validate(design);
if (!validation.Accepted || validation.Validated is null)
    throw new InvalidDataException("CircuitWeave scalar HWIR validation refused the ADD sum: " +
        string.Join("; ", validation.Diagnostics.Select(d => d.Code + " " + d.Message)));
var mlir = new ScalarCirctMlirLowerer().LowerToMlir(validation.Validated,
    new HardwareBackendOptions("circt-cli", "", null, new Dictionary<string, string>()));
var hwirSerializer = new CanonicalHwirSerializer();
string canonicalHwirDigest = hwirSerializer.ComputeSha256(design);
// Canonical serialization identity is distinct from the scalar-admission digest.
byte[] canonicalHwir = hwirSerializer.Serialize(new HwValidatedDesign(design, canonicalHwirDigest, []));

Directory.CreateDirectory(outputDirectory);
File.WriteAllBytes(Path.Combine(outputDirectory, "add-sum9.hwir.json"), canonicalHwir);
File.WriteAllText(Path.Combine(outputDirectory, "add-sum9.mlir"), mlir.Text, new UTF8Encoding(false));
string report = $"""
# CircuitWeave scalar ADD-sum slice

This is a single-output combinational projection of the source-backed `sum9` equation only.
It was constructed as typed HWIR, admitted by `ScalarCombinationalHardwareIrValidator`, and lowered with `ScalarCirctMlirLowerer`.

- Source: `{sourceFile}:{sourceLine}`
- Source content SHA-256: `{sourceSha}`
- Local source snapshot is unversioned; `HwSourceOrigin.Commit` is the documented zero sentinel, not a Git commit.
- HWIR canonical digest: `{canonicalHwirDigest}`
- Scalar-admission digest: `{validation.Validated.CanonicalDigest}`
- MLIR SHA-256: `{mlir.ContentDigest}`
- Inputs: unsigned A[7:0], operand[7:0]
- Output: sum9_out[8:0] = zero_extend(A) + zero_extend(operand)
- CIRCT scope: one combinational output. Flags, PC update, opcode decode, memory, and CPU sequencing are outside this scalar module.
- No firtool/circt-opt executable was available in WSL during this run; SystemVerilog export from this MLIR was not performed.
- This is a candidate artifact, not Golden, verified RTL, or a complete ADD instruction implementation.
""";
File.WriteAllText(Path.Combine(outputDirectory, "README.md"), report, new UTF8Encoding(false));
// Core owns the graph projection and manifest; this is a separate candidate
// publication and makes no assertion that the entire CPU was compiled.
string studioDirectory = Path.Combine(outputDirectory, "studio");
Directory.CreateDirectory(studioDirectory);
var bundle = new StudioArtifactBundleExporter().Export(design,
    new StudioExportOptions("intel8080-add-sum9-candidate", "Intel 8080 ADD sum9 candidate (not full CPU)"));
await new StudioArtifactWriter().WriteAsync(bundle, studioDirectory);
if (draft is not null)
{
    draft.RequireUnchanged(checkedSources);
    string producerAssembly = typeof(DraftInputSnapshot).Assembly.Location;
    byte[] assemblyBytes = File.ReadAllBytes(producerAssembly);
    byte[] studioManifest = File.ReadAllBytes(Path.Combine(studioDirectory, "studio.project.json"));
    byte[] preview = File.ReadAllBytes(Path.Combine(studioDirectory, "hwir-preview.json"));
    string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    byte[] receipt = JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = "hardwarebridge.intel8080.draft-add-receipt/v1",
        disposition = "candidate-only-unqualified", executionAuthentication = "not-established",
        draftManifestSha256 = draft.ManifestSha256, inputs = draft.Inputs,
        selection = new { assembly = "emu8080.Core", type = "Ops", member = "ADD", operation = "widened-sum9" },
        producer = new { assemblySha256 = Sha(assemblyBytes), assemblyVersion = typeof(DraftInputSnapshot).Assembly.GetName().Version?.ToString(),
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription },
        output = new { projectId = "intel8080-add-sum9-candidate", manifestSha256 = Sha(studioManifest),
            hwirArtifactId = "hwir", hwirPreviewSha256 = Sha(preview), canonicalHwirSha256 = Sha(canonicalHwir) },
        limitations = new[] { "Input byte matching only; no Csc capture or independent equivalence.",
            "ADD sum only; flags, CPU and RTL not produced.", "No isolated-host execution claim." }
    }, new JsonSerializerOptions { WriteIndented = true });
    using var receiptStream = new FileStream(Path.Combine(outputDirectory, "draft-add-receipt.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    receiptStream.Write(receipt);
    receiptStream.Flush(true);
}
Console.WriteLine("Studio candidate publication: " + Path.Combine(studioDirectory, "studio.project.json"));
Console.WriteLine($"PASS scalar ADD sum HWIR admitted; canonical={validation.Validated.CanonicalDigest}; MLIR={mlir.ContentDigest}; outputs={outputDirectory}");
if (staged)
{
    // Fixed bounded output envelope allows a host to keep /output on tmpfs.
    string[] names = ["add-sum9.hwir.json", "add-sum9.mlir", "draft-add-receipt.json",
        "studio/studio.project.json", "studio/hwir-preview.json", "studio/graph.json", "studio/graph.dot", "studio/source-map.json"];
    var payload = new SortedDictionary<string, string>(StringComparer.Ordinal);
    long total = 0;
    foreach (string name in names)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(outputDirectory, name.Replace('/', Path.DirectorySeparatorChar)));
        total = checked(total + bytes.Length);
        if (bytes.Length is < 1 or > 1024 * 1024 || total > 2 * 1024 * 1024)
            throw new InvalidDataException("Candidate output envelope exceeds its bound.");
        payload.Add(name, Convert.ToBase64String(bytes));
    }
    Console.WriteLine("CW8080_RESULT_V1:" + JsonSerializer.Serialize(payload));
}
