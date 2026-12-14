using System.Security.Cryptography;
using System.Text;
using CscAnalyzerCrosswalkV2;

if (args.Length == 4 && args[0] == "fresh-run")
{
    try
    {
        FreshRunMode.Validate(args[1], args[2], args[3]);
        Console.WriteLine("PASS fresh-run v2 sidecar: manifest/receipt pins, Csc analyzer file bytes, refused v1 role assertions, and fixed diagnostic statuses verified; no admission claim.");
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
    {
        Console.Error.WriteLine("FAIL fresh-run: " + error.Message);
        return 1;
    }
}

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: CscAnalyzerCrosswalkV2.Tests <Core-positive-diagnostic-fixture.json> | fresh-run <crosswalk-v2.json> <diagnostic-receipt.json> <run-directory>");
    return 2;
}

try
{
    byte[] fixture = File.ReadAllBytes(Path.GetFullPath(args[0]));
    ExpectedPins pins = new("fixture-run-001",
        "acba25512100f80b56fc3ccd14c65be55d94800cda77585c5f41a887e398f9be",
        "project-node-001",
        "244210e48437b6556980a70249a99369934a352429034cef9d7bd253b3bf2c01",
        "eff5ed34d581a4b9b8bd90773907e61dd0072631394f0515983524c4327a879f",
        "5a6e537c2ba28ef19cad9f47cbb139af0bc071b53c3969479e06ff8868284e33",
        "abfc412ce6e530df63b0dc9bf4e02bb3cb1719ab967c8f4ea3951ab5bae4ff3f");
    ExpectedAnalyzer[] rows =
    [
        new("analyzers/diagnostic.dll", 3, "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81"),
        new("analyzers/generator.dll", 4, "c6d44cf418f610e3fe9e1d9294ff43def81c6cdcad6cbb1820cff48d3aa4355d"),
        new("analyzers/support.dll", 2, "73907589101a7e8ab83178e7db2997aab7272cd02d364e8e3ecc2beccda4b631")
    ];

    string fixtureSha = Sha(fixture);
    if (!CrosswalkV2Reader.TryRead(fixture, fixtureSha, pins, rows, out CrosswalkResult? result, out string error))
        throw new InvalidDataException("Shared Core fixture refused: " + error);
    if (result is null || result.Qualification != "DiagnosticOnly" || result.Admission != "NotAdmitted" ||
        result.CscAnalyzerRowsCoverage != "Complete" || result.EvaluatedProjectAnalyzerCoverage != "Incomplete" ||
        result.DependencyClosure != "NotEstablished" || result.AnalyzerCount != 3)
        throw new InvalidDataException("Reader promoted or altered the shared diagnostic fixture.");

    Refuse(Replace(fixture, "\"role\": \"SourceGenerator\"", "\"role\": \"UnknownRole\""), fixtureSha, pins, rows, "unknown role");
    Refuse(Replace(fixture, "\"qualification\": \"DiagnosticOnly\"", "\"qualification\": \"Qualification\""), fixtureSha, pins, rows, "qualification promotion");
    Refuse(Replace(fixture, "\"admission\": \"NotAdmitted\"", "\"admission\": \"Accepted\""), fixtureSha, pins, rows, "admission promotion");
    byte[] casingDrift = Replace(fixture, "\"qualification\":", "\"Qualification\":");
    Refuse(casingDrift, Sha(casingDrift), pins, rows, "property-name casing drift");
    Refuse(Replace(fixture, "\"dependencyClosure\": \"NotEstablished\"", "\"dependencyClosure\": \"StaticAssemblyRefOnly\""), fixtureSha, pins, rows, "closure promotion");
    Refuse(Replace(fixture, "\"projectCaptureSha256\": \"" + pins.ProjectCaptureSha256 + "\"",
        "\"projectCaptureSha256\": \"" + ShaText("mutated-project") + "\""), fixtureSha, pins, rows, "project pin mutation");
    Refuse(Replace(fixture, "\"ordinal\": 1", "\"ordinal\": 0"), fixtureSha, pins, rows, "row order mutation");
    Refuse(Replace(fixture, "\"path\": \"analyzers/generator.dll\"", "\"path\": \"../generator.dll\""), fixtureSha, pins, rows, "path escape");
    byte[] duplicate = Replace(fixture, "\"qualification\": \"DiagnosticOnly\"",
        "\"qualification\": \"DiagnosticOnly\", \"qualification\": \"DiagnosticOnly\"");
    Refuse(duplicate, Sha(duplicate), pins, rows, "duplicate property");
    byte[] trailing = fixture.Concat(" {}"u8.ToArray()).ToArray();
    Refuse(trailing, Sha(trailing), pins, rows, "trailing JSON content");
    Refuse(fixture, ShaText("wrong external document digest"), pins, rows, "external document digest");

    Console.WriteLine("PASS shared Core fixture and 10 fail-closed vectors; HardwareBridge reader remains structural DiagnosticOnly/NotAdmitted.");
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
    ArgumentException or CryptographicException)
{
    Console.Error.WriteLine("FAIL " + error.Message);
    return 1;
}

static void Refuse(byte[] document, string docSha, ExpectedPins pins,
    IReadOnlyList<ExpectedAnalyzer> rows, string label)
{
    if (CrosswalkV2Reader.TryRead(document, docSha, pins, rows, out _, out _))
        throw new InvalidDataException("Expected refusal for " + label + ".");
}

static byte[] Replace(byte[] document, string oldValue, string newValue)
{
    string json = Encoding.UTF8.GetString(document);
    if (!json.Contains(oldValue, StringComparison.Ordinal))
        throw new InvalidDataException("Mutation token missing: " + oldValue);
    return Encoding.UTF8.GetBytes(json.Replace(oldValue, newValue, StringComparison.Ordinal));
}

static string Sha(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
static string ShaText(string value) => Sha(Encoding.UTF8.GetBytes(value));
