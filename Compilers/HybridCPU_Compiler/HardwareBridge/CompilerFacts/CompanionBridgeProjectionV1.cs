// Typed projection of the existing Roslyn Companion/CIL body world. Built only in the opt-in Companion project.
#if HARDWAREBRIDGE_COMPANION
using System.Security.Cryptography;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using HybridCPU.Compiler.Cil;
using HybridCPU.Compiler.Roslyn;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using Microsoft.CodeAnalysis.CSharp;

namespace HybridCPU.Compiler.HardwareBridge.CompilerFacts;

/// <summary>Result of a single owned Companion invocation; candidate-only even on admission success.</summary>
public sealed record BridgeCompanionExportV1(BridgeSourceSnapshotV1 Source, BridgeCompilerFactsV1 Facts);

/// <summary>
/// Calls existing Companion once on caller-owned immutable copies; does not import CIL itself,
/// infer a source root, load assemblies, execute PE bytes or qualify hardware.
/// </summary>
public static class CompanionBridgeProjectionV1
{
    public static BridgeCompanionExportV1 CompileBodyWorld(
        CompanionSourceRequestV1 request, RestrictedCilImporterV1 importer,
        IReadOnlyList<RestrictedCilMethodSelectorV1> roots,
        IReadOnlyList<int> bodyReferenceIndices, IReadOnlyList<int> metadataReferenceIndices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(importer);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(bodyReferenceIndices);
        ArgumentNullException.ThrowIfNull(metadataReferenceIndices);
        cancellationToken.ThrowIfCancellationRequested();
        // Validate the original request before allocating any extra reference copies.
        BridgeSourceRequestV1 original = Describe(request, FreezeRoots(roots), bodyReferenceIndices, metadataReferenceIndices);
        BridgeSourceSnapshotV1 first = Snapshot(original, cancellationToken);
        // Snapshot all inputs a second time, now into bridge-owned buffers. An intervening
        // caller mutation must be detected rather than claimed as matching Companion input.
        CompanionSourceDocumentV1[] documents = request.Documents
            .Select(d => new CompanionSourceDocumentV1(d.VirtualPath, d.Text)).ToArray();
        ReadOnlyMemory<byte>[] images = request.ReferenceImages
            .Select(i => (ReadOnlyMemory<byte>)i.ToArray()).ToArray();
        RestrictedCilMethodSelectorV1[] selected = FreezeRoots(roots);
        int[] body = bodyReferenceIndices.ToArray(), metadata = metadataReferenceIndices.ToArray();
        CompanionSourceRequestV1 ownedRequest = new CompanionSourceRequestV1(request.AssemblyName,
            Array.AsReadOnly(documents), Array.AsReadOnly(images)) { Language = request.Language };
        BridgeSourceSnapshotV1 owned = Snapshot(Describe(ownedRequest, selected, body, metadata), cancellationToken);
        if (!string.Equals(first.SnapshotDigest, owned.SnapshotDigest, StringComparison.Ordinal))
            throw new ArgumentException("Source/reference inputs changed during the immutable ownership transfer.");
        cancellationToken.ThrowIfCancellationRequested();
        ManagedSourceBodyWorldResultV1 compiled = ManagedSourceCompanionV1.CompileBodyWorld(
            ownedRequest, importer, Array.AsReadOnly(selected), body, metadata, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(owned, Project(owned, compiled, cancellationToken));
    }

    private static RestrictedCilMethodSelectorV1[] FreezeRoots(IReadOnlyList<RestrictedCilMethodSelectorV1> roots)
    {
        static RestrictedCilGenericArgumentV1[]? Copy(IReadOnlyList<RestrictedCilGenericArgumentV1>? arguments)
        {
            if (arguments is null) return null;
            RestrictedCilGenericArgumentV1[] owned = arguments.Take(9).ToArray();
            if (owned.Length > 8 || owned.Length != arguments.Count ||
                owned.Any(arg => arg is null || string.IsNullOrWhiteSpace(arg.StableTypeIdentity) ||
                    !Enum.IsDefined(arg.CarrierType)))
                throw new ArgumentException("Invalid or oversized Companion root generic arguments.");
            return owned;
        }

        RestrictedCilMethodSelectorV1[] selected = roots.Take(BridgeSourceSnapshotV1.MaxRoots + 1).ToArray();
        if (selected.Length is < 1 or > BridgeSourceSnapshotV1.MaxRoots || selected.Length != roots.Count)
            throw new ArgumentException("Invalid or unstable Companion root count.", nameof(roots));
        for (int i = 0; i < selected.Length; i++)
        {
            RestrictedCilMethodSelectorV1 root = selected[i] ?? throw new ArgumentException("Missing Companion root.", nameof(roots));
            selected[i] = root with
            {
                GenericTypeArguments = Copy(root.GenericTypeArguments),
                GenericMethodArguments = Copy(root.GenericMethodArguments)
            };
        }
        return selected;
    }

    private static BridgeSourceRequestV1 Describe(
        CompanionSourceRequestV1 request, IReadOnlyList<RestrictedCilMethodSelectorV1> roots,
        IReadOnlyList<int> body, IReadOnlyList<int> metadata)
    {
        return new(request.AssemblyName, request.Language.ToString(),
            request.Documents.Select(d => new BridgeSourceTextV1(d.VirtualPath, d.Text)).ToArray(),
            request.ReferenceImages,
            roots.Select(r => new BridgeRootSelectorV1(r.TypeName, r.MethodName, r.MetadataToken,
                (r.GenericTypeArguments ?? []).Select(GenericName).ToArray(),
                (r.GenericMethodArguments ?? []).Select(GenericName).ToArray())).ToArray(),
            body, metadata);
    }

    private static string GenericName(RestrictedCilGenericArgumentV1 arg) =>
        arg.StableTypeIdentity + ":" + arg.CarrierType;

    private static BridgeSourceSnapshotV1 Snapshot(BridgeSourceRequestV1 input, CancellationToken ct) =>
        BridgeSourceSnapshotV1.Capture(input, ManagedSourceCompanionV1.SourceAdmissionPolicy,
            HybridCPU.Compiler.Core.IR.HybridCpuCompilerContract.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            typeof(CSharpCompilation).Assembly.GetName().Version!.ToString(), ct);

    /// <summary>Rejects stale source maps, unowned dependency PE, partial graphs and ambiguous root binding.</summary>
    public static BridgeCompilerFactsV1 Project(BridgeSourceSnapshotV1 snapshot,
        ManagedSourceBodyWorldResultV1 compiled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(compiled);
        cancellationToken.ThrowIfCancellationRequested();
        ManagedSourceCompanionResultV1 source = compiled.Source;
        List<BridgeDiagnosticV1> diagnostics = new List<BridgeDiagnosticV1>();
        if (source is null) return BridgeCompilerFactsV1.Rejected(snapshot.SnapshotDigest,
            "HB2000", "Companion source result is absent.");
        diagnostics.AddRange(source.Diagnostics.Select(d => new BridgeDiagnosticV1("Roslyn", d.Id, d.Severity,
            d.Message, d.Document, d.Start, d.Length)));
        if (compiled.Compilation is { } reported)
            diagnostics.AddRange(reported.Diagnostics.Select(d => new BridgeDiagnosticV1("CIL", d.Code, "Diagnostic",
                d.Message, d.StableSourceIdentity)));
        BridgeCompilerFactsV1 Fail(string code, string message)
        {
            BridgeCompilerFactsV1 rejected = BridgeCompilerFactsV1.Rejected(snapshot.SnapshotDigest, code, message);
            return rejected with { Diagnostics = Array.AsReadOnly(diagnostics.Concat(rejected.Diagnostics)
                .OrderBy(d => d.Layer, StringComparer.Ordinal).ThenBy(d => d.Code, StringComparer.Ordinal)
                .ThenBy(d => d.Message, StringComparer.Ordinal).ToArray()) };
        }
        if (!snapshot.HasConsistentDigest() ||
            snapshot.Documents.Count == 0 || snapshot.Roots.Count == 0)
            return Fail("HB2001", "Unknown or empty source snapshot.");
        if (source.Pe is null || source.Pdb is null || source.ArtifactIdentity is null ||
            source.SourceInputDigest is null || !IsSha(source.SourceInputDigest))
            return Fail("HB2002", "Companion emission, SourceInputDigest or exact artifact identity missing.");
        if (!source.ArtifactIdentity.Matches(source.Pe, source.Pdb) ||
            source.ArtifactIdentity.Schema != CompanionArtifactIdentityV1.SchemaV1)
            return Fail("HB2003", "Companion PE/PDB identity mismatch.");
        if (compiled.Compilation is not { Status: RestrictedCilImportStatusV1.Success, Graph: not null } graph ||
            graph.Graph.BodyWorldMode != ManagedBodyWorldModeV1.StandaloneRestrictedModule)
            return Fail("HB2004", "Closed StandaloneRestrictedModule call graph was not admitted.");
        if (string.IsNullOrWhiteSpace(graph.Graph.GraphDigest) ||
            string.IsNullOrWhiteSpace(graph.Graph.ContractDigest) ||
            graph.Methods.Count is < 1 or > 256 || graph.Graph.Edges.Count > 16384 ||
            graph.Graph.RootIdentities.Count != snapshot.Roots.Count ||
            graph.Graph.MethodIdentities.Count != graph.Methods.Count)
            return Fail("HB2005", "Incomplete graph or bridge method/edge budget exceeded.");
        if (graph.Graph.RootIdentities.Distinct(StringComparer.Ordinal).Count() != graph.Graph.RootIdentities.Count ||
            graph.Graph.MethodIdentities.Distinct(StringComparer.Ordinal).Count() != graph.Graph.MethodIdentities.Count)
            return Fail("HB2006", "Duplicate graph identity.");
        if (graph.Methods.Select(m => m.Identity.StableIdentity).Distinct(StringComparer.Ordinal).Count() != graph.Methods.Count)
            return Fail("HB2006", "Duplicate imported method identity.");
        Dictionary<string, ManagedCompiledMethodV1> methods = graph.Methods.ToDictionary(m => m.Identity.StableIdentity, StringComparer.Ordinal);
        if (
            graph.Graph.MethodIdentities.Any(id => !methods.ContainsKey(id)) ||
            graph.Graph.RootIdentities.Any(id => !methods.ContainsKey(id)) ||
            graph.Graph.Edges.Any(e => !methods.ContainsKey(e.CallerIdentity) ||
                                       !methods.ContainsKey(e.CalleeIdentity)))
            return Fail("HB2007", "Call graph is not closed over its declared method identities.");
        HashSet<string> boundRoots = new HashSet<string>(StringComparer.Ordinal);
        List<(BridgeRootSelectorV1 Selector, ManagedMethodIdentityV1 Identity)> primaryRoots = new List<(BridgeRootSelectorV1 Selector, ManagedMethodIdentityV1 Identity)>();
        foreach (BridgeRootSelectorV1 root in snapshot.Roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManagedMethodIdentityV1[] matches = graph.Graph.RootIdentities.Select(id => methods[id].Identity).Where(id =>
                id.DeclaringType == root.TypeName && id.MethodName == root.MethodName &&
                (root.MetadataToken is null || id.MetadataToken == root.MetadataToken) &&
                (id.GenericTypeArguments ?? []).Select(GenericName).SequenceEqual(root.TypeArguments) &&
                (id.GenericMethodArguments ?? []).Select(GenericName).SequenceEqual(root.MethodArguments)).ToArray();
            if (matches.Length != 1 || !boundRoots.Add(matches[0].StableIdentity))
                return Fail("HB2008", "Each root selector must resolve to one distinct graph root.");
            if (!string.Equals(methods[matches[0].StableIdentity].Import.Provenance?.PeSha256,
                    source.ArtifactIdentity.PeSha256, StringComparison.OrdinalIgnoreCase))
                return Fail("HB2008", "A source root must belong to the emitted Companion PE.");
            primaryRoots.Add((root, matches[0]));
        }
        try
        {
            if (!MatchesPrimary(source.Pe, snapshot.AssemblyName, primaryRoots, cancellationToken))
                return Fail("HB2008", "Primary assembly, module, MethodDef or generic arity differs, or the name is ambiguous. Supply an exact MethodDef for overloads.");
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException)
        {
            return Fail("HB2008", "Malformed primary module or MethodDef metadata.");
        }
        string primary = source.ArtifactIdentity.PeSha256;
        HashSet<string> owned = snapshot.References.Where(r => r.Role == "owned-body")
            .Select(r => r.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<BridgeMethodFactV1> projected = new List<BridgeMethodFactV1>();
        bool foundPrimaryBody = false;
        int _rows = 0;
        List<BridgeMapRowV1> mapRows = new List<BridgeMapRowV1>();
        foreach (ManagedCompiledMethodV1 method in graph.Methods.OrderBy(m => m.Identity.StableIdentity, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RestrictedCilProvenanceV1? provenance = method.Import.Provenance;
            if (method.Import.Status != RestrictedCilImportStatusV1.Success ||
                method.Identity.MetadataToken is <= 0x06000000 or > 0x06ffffff ||
                method.Import.Program is null || provenance is null || !IsSha(provenance.PeSha256) ||
                ( !string.Equals(provenance.PeSha256, primary, StringComparison.OrdinalIgnoreCase) &&
                 !owned.Contains(provenance.PeSha256)) ||
                !string.Equals(method.Identity.StableIdentity, provenance.MethodIdentity, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(method.Identity.CanonicalSignature) ||
                string.IsNullOrWhiteSpace(method.Identity.IdentityDigest))
                return Fail("HB2009", "Method status, exact signature or body PE provenance is invalid/unowned.");
            if (method.DirectCalleeIdentities.Any(c => !methods.ContainsKey(c)))
                return Fail("HB2010", "Direct callee has no imported body.");
            projected.Add(new(method.Identity.StableIdentity, method.Identity.AssemblyIdentity,
                method.Identity.ModuleName, method.Identity.DeclaringType, method.Identity.MethodName,
                method.Identity.CanonicalSignature, method.Identity.MetadataToken,
                method.Identity.IdentityDigest, provenance.PeSha256.ToUpperInvariant(), method.Import.Status.ToString(),
                Array.AsReadOnly(method.DirectCalleeIdentities.Order(StringComparer.Ordinal).ToArray())));
            diagnostics.AddRange(method.Import.Diagnostics.Select(d => new BridgeDiagnosticV1("CIL-method",
                d.Code, "Diagnostic", d.Message, d.StableSourceIdentity)));
            if (!string.Equals(provenance.PeSha256, primary, StringComparison.OrdinalIgnoreCase))
            {
                // The primary PDB must never be applied to a dependency method.
                if (compiled.SourceMaps.ContainsKey(method.Identity.StableIdentity))
                    return Fail("HB2011", "Dependency method was incorrectly mapped with the primary PDB.");
                continue;
            }
            foundPrimaryBody = true;
            if (!compiled.SourceMaps.TryGetValue(method.Identity.StableIdentity, out ManagedSourceMapV1? map) ||
                map is null || !string.Equals(map.PeSha256, primary, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(map.PdbSha256, source.ArtifactIdentity.PdbSha256, StringComparison.OrdinalIgnoreCase))
                return Fail("HB2012", "Primary method source-map PE/PDB identity is missing or stale.");
            ManagedSourceMapV1 fresh;
            try { fresh = ManagedSourceMapV1.Create(method.Import, source.Pe, source.Pdb); }
            catch (ArgumentException) { return Fail("HB2013", "Portable PDB is malformed or does not match the primary PE."); }
            if (!string.Equals(map.Digest, fresh.Digest, StringComparison.Ordinal))
                return Fail("HB2014", "Existing primary source-map content does not match source/PE/PDB.");
            foreach (ManagedSourceMapRowV1 row in map.Rows.OrderBy(r => r.IrIndex).ThenBy(r => r.IlOffset))
            {
                if (row.MethodToken != method.Identity.MetadataToken)
                    return Fail("HB2014", "Source-map MethodDef differs from the imported method.");
                if (++_rows > 65536) return Fail("HB2015", "Source-map row budget exceeded.");
                mapRows.Add(new(method.Identity.StableIdentity, map.PeSha256.ToUpperInvariant(), map.PdbSha256!.ToUpperInvariant(),
                    row.MethodToken, row.IlOffset, row.IrIndex, row.Document, row.DocumentChecksum,
                    row.Line, row.Column));
            }
        }
        if (!foundPrimaryBody) return Fail("HB2017", "No primary-module method body was imported.");
        if (compiled.SourceMaps.Keys.Any(key => !methods.ContainsKey(key)) ||
            graph.Graph.Edges.Any(e => !methods[e.CallerIdentity].DirectCalleeIdentities.Contains(e.CalleeIdentity)))
            return Fail("HB2016", "Unexpected source-map owner or disagreement between edges and direct callees.");
        BridgeEdgeFactV1[] edges = graph.Graph.Edges.OrderBy(e => e.StableId, StringComparer.Ordinal)
            .Select(e => new BridgeEdgeFactV1(e.StableId, e.CallerIdentity, e.CalleeIdentity,
                e.CallerIlOffset, e.MetadataToken)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        return new(BridgeCompilerFactsV1.SchemaId, "Candidate", snapshot.SnapshotDigest,
            source.SourceInputDigest.ToUpperInvariant(), source.ArtifactIdentity.Schema, source.ArtifactIdentity.PeSha256.ToUpperInvariant(),
            source.ArtifactIdentity.PdbSha256!.ToUpperInvariant(), graph.Graph.GraphDigest, graph.Graph.ContractDigest,
            graph.Status.ToString(), Array.AsReadOnly(graph.Graph.RootIdentities.Order(StringComparer.Ordinal).ToArray()),
            Array.AsReadOnly(projected.ToArray()), Array.AsReadOnly(edges), Array.AsReadOnly(mapRows.ToArray()),
            Array.AsReadOnly(diagnostics.OrderBy(d => d.Layer, StringComparer.Ordinal)
                .ThenBy(d => d.Code, StringComparer.Ordinal).ThenBy(d => d.Message, StringComparer.Ordinal).ToArray()));

    }

    // The PE digest commits to the MVID. Read the very same image without
    // loading code or resolving an assembly by name on the host.
    private static bool MatchesPrimary(byte[] image, string assemblyName,
        List<(BridgeRootSelectorV1 Selector, ManagedMethodIdentityV1 Identity)> roots, CancellationToken token)
    {
        using PEReader pe = new PEReader(new MemoryStream(image, writable: false));
        if (!pe.HasMetadata) return false;
        MetadataReader reader = pe.GetMetadataReader(MetadataReaderOptions.None);
        if (!reader.IsAssembly) return false;
        AssemblyDefinition assembly = reader.GetAssemblyDefinition();
        ModuleDefinition module = reader.GetModuleDefinition();
        if (reader.GetGuid(module.Mvid) == Guid.Empty || reader.GetString(assembly.Name) != assemblyName)
            return false;
        // Same assembly descriptor as RestrictedCilImporterV1.
        string identity = string.Join(',', assemblyName, assembly.Version,
            assembly.Culture.IsNil ? "neutral" : reader.GetString(assembly.Culture),
            assembly.PublicKey.IsNil ? "none" : Convert.ToHexStringLower(SHA256.HashData(reader.GetBlobBytes(assembly.PublicKey))));
        string moduleName = reader.GetString(module.Name);
        Dictionary<(string TypeName, string MethodName), int> counts = roots.Where(r => r.Selector.MetadataToken is null)
            .Select(r => (r.Selector.TypeName, r.Selector.MethodName)).Distinct().ToDictionary(k => k, _ => 0);
        string TypeName(TypeDefinition type) => type.Namespace.IsNil ? reader.GetString(type.Name) :
            reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
        if (counts.Count != 0)
        {
            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                token.ThrowIfCancellationRequested();
                TypeDefinition type = reader.GetTypeDefinition(handle);
                string name = TypeName(type);
                foreach (MethodDefinitionHandle method in type.GetMethods())
                {
                    (string name, string) key = (name, reader.GetString(reader.GetMethodDefinition(method).Name));
                    if (counts.TryGetValue(key, out int seen)) counts[key] = seen + 1;
                }
            }
            if (counts.Values.Any(n => n != 1)) return false;
        }
        foreach ((BridgeRootSelectorV1? selector, ManagedMethodIdentityV1? id) in roots)
        {
            token.ThrowIfCancellationRequested();
            if (id.AssemblyIdentity != identity || id.ModuleName != moduleName ||
                id.MetadataToken is <= 0x06000000 or > 0x06ffffff) return false;
            MethodDefinitionHandle handle = MetadataTokens.MethodDefinitionHandle(id.MetadataToken & 0x00ffffff);
            MethodDefinition method = reader.GetMethodDefinition(handle);
            TypeDefinition type = reader.GetTypeDefinition(method.GetDeclaringType());
            if (TypeName(type) != selector.TypeName || reader.GetString(method.Name) != selector.MethodName ||
                type.GetGenericParameters().Count != selector.TypeArguments.Count ||
                method.GetGenericParameters().Count != selector.MethodArguments.Count) return false;
        }
        return true;
    }

    private static bool IsSha(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);
}
#endif
