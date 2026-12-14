using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

const int ExpectedBytes = 21_738;
const string ExpectedSha256 = "1c5d50c7ef7b51284dc42ea921d675a25867c58c0e943b9a906c429db2c8de97";
const string ExpectedRunId = "20261210T104320612Z-11974b5b76ed4eefb81b54796458deaa";

string fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "project-analyzer-reconciliation.json");
byte[] fixtureBytes = File.ReadAllBytes(fixturePath);
Require(fixtureBytes.Length == ExpectedBytes, "Pinned r6 receipt length changed.");
Require(StringComparer.Ordinal.Equals(Convert.ToHexString(SHA256.HashData(fixtureBytes)).ToLowerInvariant(), ExpectedSha256),
    "Pinned r6 receipt SHA-256 changed.");

using (JsonDocument receipt = JsonDocument.Parse(fixtureBytes))
    Validate(receipt.RootElement);

JsonNode positive = JsonNode.Parse(fixtureBytes) ?? throw new InvalidDataException("Receipt is not a JSON value.");
positive["projectAnalyzerCoverage"] = "Complete";
ExpectRefused(positive, "Coverage promotion was accepted.");

JsonNode collapsedPhase = JsonNode.Parse(fixtureBytes) ?? throw new InvalidDataException("Receipt is not a JSON value.");
collapsedPhase["sameInvocationTargetPhaseAnalyzerCounts"]!["beforeCoreCompile"] = 2;
ExpectRefused(collapsedPhase, "Final Csc roots were collapsed into early GeneratorInputs coverage.");

JsonNode projectPromotion = JsonNode.Parse(fixtureBytes) ?? throw new InvalidDataException("Receipt is not a JSON value.");
projectPromotion["counts"]!["exactCscFinalAnalyzerRoots"] = 2;
ExpectRefused(projectPromotion, "Final Csc root count mutation was accepted.");

Console.WriteLine(JsonSerializer.Serialize(new
{
    result = "Passed",
    runId = ExpectedRunId,
    fixtureBytes = ExpectedBytes,
    fixtureSha256 = ExpectedSha256,
    projectGeneratorInputRoots = 2,
    exactCscFinalAnalyzerRoots = 10,
    phaseCounts = new { resolveLockFileAnalyzers = 3, resolveTargetingPackAssets = 11, beforeCoreCompile = 10 },
    projectAnalyzerCoverage = "Incomplete",
    coveragePromotionRefused = true,
    phaseCollapseRefused = true,
    finalRootCountMutationRefused = true
}, new JsonSerializerOptions { WriteIndented = true }));

static void Validate(JsonElement receipt)
{
    Require(Text(receipt, "schema") == "hardwarebridge.csc-final-analyzer-project-reconciliation/v1", "Unexpected receipt schema.");
    Require(Text(receipt, "runId") == ExpectedRunId, "Receipt run ID changed.");
    Require(Text(receipt, "nodeKey") == "emu8080.Core/net11.0/Release", "Receipt node changed.");
    Require(Text(receipt, "qualification") == "DiagnosticOnly", "Diagnostic qualification was promoted.");
    Require(Text(receipt, "admission") == "NotAdmitted", "Admission was promoted.");
    Require(Text(receipt, "projectAnalyzerCoverage") == "Incomplete", "Project analyzer coverage must remain incomplete.");
    Require(Text(receipt, "dependencyClosure") == "NotEstablished", "Dependency closure was promoted.");
    Require(!receipt.GetProperty("sdkClosureComplete").GetBoolean(), "SDK closure was promoted.");
    Require(Text(receipt, "generatorCallbacks") == "NotEstablished", "Generator callback completeness was promoted.");
    Require(Text(receipt, "acceptedZeroOutput") == "NotEstablished", "Zero-output acceptance was promoted.");

    JsonElement project = receipt.GetProperty("projectEvaluation");
    Require(Int(project, "generatorInputAnalyzerCount") == 2, "Early project GeneratorInputs phase must retain two rows.");
    JsonElement counts = receipt.GetProperty("counts");
    Require(Int(counts, "projectGeneratorInputAnalyzerRoots") == 2, "Project GeneratorInputs root count changed.");
    Require(Int(counts, "exactCscFinalAnalyzerRoots") == 10, "Final Csc root count changed.");
    Require(Int(counts, "matchingProjectGeneratorInputRoots") == 2, "Project-to-final match count changed.");
    Require(Int(counts, "finalCscRootsMissingFromProjectGeneratorInputs") == 8, "Missing-from-early-phase count changed.");

    JsonElement phaseCounts = receipt.GetProperty("sameInvocationTargetPhaseAnalyzerCounts");
    Require(Int(phaseCounts, "resolveLockFileAnalyzers") == 3, "ResolveLockFileAnalyzers phase count changed.");
    Require(Int(phaseCounts, "resolveTargetingPackAssets") == 11, "ResolveTargetingPackAssets phase count changed.");
    Require(Int(phaseCounts, "beforeCoreCompile") == 10, "BeforeCoreCompile final phase count changed.");

    JsonElement phases = receipt.GetProperty("sameInvocationTargetPhases");
    Require(phases.GetArrayLength() == 3, "Target phase inventory changed.");
    RequirePhase(phases[0], "ResolveLockFileAnalyzers", 3, 2);
    RequirePhase(phases[1], "ResolveTargetingPackAssets", 11, 10);
    RequirePhase(phases[2], "BeforeCoreCompile", 10, 10);
}

static void RequirePhase(JsonElement phase, string name, int rows, int finalRootMatches)
{
    Require(Text(phase, "targetName") == name, "Phase name/order changed for " + name + ".");
    Require(Int(phase, "analyzerItemCount") == rows, "Phase item count changed for " + name + ".");
    Require(Int(phase, "matchingFinalCscRootCount") == finalRootMatches, "Final-root match count changed for " + name + ".");
}

static void ExpectRefused(JsonNode node, string message)
{
    try
    {
        using JsonDocument document = JsonDocument.Parse(node.ToJsonString());
        Validate(document.RootElement);
    }
    catch (InvalidDataException)
    {
        return;
    }
    throw new InvalidDataException(message);
}

static string Text(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new InvalidDataException("Missing text field " + property + ".");

static int Int(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.TryGetInt32(out int number)
        ? number : throw new InvalidDataException("Missing integer field " + property + ".");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
