using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

[Generator]
public sealed class AnalyzerConfigWitnessGenerator : ISourceGenerator
{
    private static readonly DiagnosticDescriptor MissingOption = new(
        "R40AC001", "Missing analyzer config witness", "Required global option 'cw.capture_probe_nonce' is missing",
        "R40", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(GeneratorInitializationContext context) { }

    public void Execute(GeneratorExecutionContext context)
    {
        if (!context.AnalyzerConfigOptions.GlobalOptions.TryGetValue("cw.capture_probe_nonce", out string? nonce) ||
            string.IsNullOrWhiteSpace(nonce))
        {
            context.ReportDiagnostic(Diagnostic.Create(MissingOption, Location.None));
            return;
        }

        string literal = SymbolDisplay.FormatLiteral(nonce, quote: true);
        string source = "namespace ProbeOutput { public static class ConfigValue { public const string Value = " +
            literal + "; } }";
        context.AddSource("CapturedConfigValue.g.cs", SourceText.From(source, Encoding.UTF8));
    }
}
