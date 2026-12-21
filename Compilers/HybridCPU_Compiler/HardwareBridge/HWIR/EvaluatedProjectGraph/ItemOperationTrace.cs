using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;

// Evaluation-only probes. MSBuild expands each item vector at its position in
// the item pass, including inside imported groups and the selected Choose arm.
// The untouched evaluation is the authority for all compiler inputs.
internal static class ItemOperationTrace
{
    private const int MaximumOperations = 4096;
    private const int MaximumSnapshotItems = 65_536;

    private sealed record Probe(string Kind, string Operation, string Expression, string Source,
        int Line, int Column, string Before, string After);

    internal static object[] Observe(Project original, ProjectInstance instance)
    {
        using ProjectCollection collection = new(new Dictionary<string, string>(instance.GlobalProperties,
            StringComparer.OrdinalIgnoreCase));
        Project instrumented = new(instance.FullPath, instance.GlobalProperties, null, collection,
            ProjectLoadSettings.RecordDuplicateButNotCircularImports);
        string prefix = "_HBObservation" + Guid.NewGuid().ToString("N");
        string orderKind = prefix + "Order";
        Dictionary<string, Probe> probes = new(StringComparer.Ordinal);
        var documents = instrumented.Imports.Select(import => import.ImportedProject)
            .Prepend(instrumented.Xml).Distinct().ToArray();
        foreach (ProjectRootElement document in documents)
        {
            foreach (ProjectItemElement item in document.Items.ToArray())
            {
                if (item.Parent is not ProjectItemGroupElement group || group.Parent is ProjectTargetElement ||
                    string.IsNullOrEmpty(item.Update) && string.IsNullOrEmpty(item.Remove)) continue;
                if (probes.Count >= MaximumOperations)
                    throw new InvalidDataException("Too many evaluation operations for the bounded item probe.");
                string key = probes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                bool update = !string.IsNullOrEmpty(item.Update);
                string expression = update ? item.Update : item.Remove;
                if (expression.Length > 4096 || item.ItemType.Length > 4096 || document.FullPath.Length > 4096)
                    throw new InvalidDataException("Item observation exceeds the text limit.");
                Probe probe = new(item.ItemType, update ? "Update" : "Remove", expression,
                    document.FullPath, item.Location.Line, item.Location.Column, prefix + "Before" + key, prefix + "After" + key);
                probes.Add(key, probe);
                // A separate marker survives even when both vectors are empty.
                // Its evaluated order, not document enumeration order, drives the trace.
                string vector = "@(" + item.ItemType + ")";
                ProjectItemElement marker = document.CreateItemElement(orderKind, key);
                // Evaluate the marker at the same item boundary. A false condition
                // skips the operation, whereas a true condition with no matches
                // still contributes an ordered row with identical snapshots.
                if (!string.IsNullOrEmpty(item.Condition)) marker.Condition = item.Condition;
                group.InsertBeforeChild(marker, item);
                group.InsertBeforeChild(document.CreateItemElement(probe.Before, vector), item);
                group.InsertAfterChild(document.CreateItemElement(probe.After, vector), item);
            }
        }
        if (probes.Count == 0)
        {
            VerifyReplay(original, instrumented, prefix);
            return [];
        }
        instrumented.MarkDirty();
        instrumented.ReevaluateIfNecessary();
        VerifyReplay(original, instrumented, prefix);
        List<object> effects = [];
        int remaining = MaximumSnapshotItems;
        foreach (ProjectItem marker in instrumented.GetItems(orderKind))
        {
            if (!probes.Remove(marker.EvaluatedInclude, out Probe? probe))
                throw new InvalidDataException("Unrecognized or repeated item operation marker.");
            var before = instrumented.GetItems(probe.Before);
            var after = instrumented.GetItems(probe.After);
            if (before.Count > remaining || after.Count > remaining - before.Count)
                throw new InvalidDataException("Item observation exceeds the snapshot budget.");
            remaining -= before.Count + after.Count;
            string beforeSha256 = Digest(before);
            string afterSha256 = Digest(after);
            if (probe.Operation == "Update" && before.Count != after.Count ||
                probe.Operation == "Remove" && (after.Count > before.Count ||
                    after.Count == before.Count && beforeSha256 != afterSha256))
                throw new InvalidDataException("Inconsistent item operation snapshots.");
            effects.Add(new { sequence = effects.Count, operation = probe.Operation, kind = probe.Kind,
                source = probe.Source, line = probe.Line, column = probe.Column, expression = probe.Expression,
                beforeCount = before.Count, afterCount = after.Count, beforeSha256, afterSha256 });
        }
        foreach (Probe skipped in probes.Values)
        {
            var before = instrumented.GetItems(skipped.Before);
            var after = instrumented.GetItems(skipped.After);
            if (before.Count > remaining || after.Count > remaining - before.Count)
                throw new InvalidDataException("Skipped item observation exceeds the snapshot budget.");
            remaining -= before.Count + after.Count;
            if (before.Count != after.Count || Digest(before) != Digest(after))
                throw new InvalidDataException("A skipped operation changed the observed item vector.");
        }
        return effects.ToArray();
    }

    private static void VerifyReplay(Project original, Project replay, string prefix)
    {
        static IEnumerable<(string, string)> Imports(Project project) =>
            project.ImportsIncludingDuplicates.Select(import =>
                (import.ImportingElement.ContainingProject.FullPath, import.ImportedProject.FullPath));
        if (!Imports(original).SequenceEqual(Imports(replay)))
            throw new InvalidDataException("Item probe changed the imported project sequence.");
        var kinds = original.ItemTypes.Concat(replay.ItemTypes)
            .Where(kind => !kind.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string kind in kinds)
            if (Digest(original.GetItems(kind)) != Digest(replay.GetItems(kind)))
                throw new InvalidDataException("Item probe changed the evaluated items for " + kind);
    }

    private static string Digest(IEnumerable<ProjectItem> items)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (ProjectItem item in items)
        {
            var metadata = item.Metadata.OrderBy(value => value.Name, StringComparer.Ordinal)
                .Select(value => new { name = value.Name, value = value.EvaluatedValue });
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { include = item.EvaluatedInclude, metadata }));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
