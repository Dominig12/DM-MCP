using System.Text.Json;
using System.Text.Json.Serialization;

internal static class SemanticEditFingerprints
{
    internal sealed record Implementation(string file, string fingerprint);
    internal sealed record Procedure(string file, string symbolId, string fingerprint);
    internal sealed record Observation(int version, string declarations, string implementations, string implementationScope,
        string preprocessor, Implementation[] files, Procedure[] procedures, bool proceduresTruncated, long hashedBytes);
    internal sealed record Baseline(string environment, SourceSnapshots.Entry[] sources, Observation edit,
        string[] includeFreeShards);
    internal sealed record Selection([property: JsonIgnore] int[] restore, string[] restoredShards, string[] invalidatedShards,
        string[] changedImplementationFiles, int changedImplementationFileCount, bool implementationFilesTruncated,
        string[] changedProcedures, bool proceduresTruncated);

    private static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static Observation? Normalize(JsonElement native, string root, Dictionary<string, SourceSnapshots.Entry> inventory,
        CancellationToken token)
    {
        if (native.GetProperty("status").GetString() != "observed") return null;
        if (native.GetProperty("version").GetInt32() != 1) return null;
        var files = new Dictionary<string, Implementation>(Paths);
        string? Local(JsonElement value)
        {
            var path = value.GetString();
            if (path is null || !Path.IsPathFullyQualified(path)) return null;
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            return inventory.GetValueOrDefault(relative)?.file;
        }

        foreach (var row in native.GetProperty("files").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var file = Local(row[0]);
            if (file is null || !files.TryAdd(file, new(file, Digest(row[1])))) return null;
        }

        var procedures = new List<Procedure>();
        foreach (var row in native.GetProperty("procedures").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var file = Local(row.GetProperty("file"));
            if (file is null) return null;
            var symbol = row.GetProperty("symbolId").GetString();
            if (symbol is not {Length: > 0 and <= 16_384}) return null;
            procedures.Add(new(file, symbol, Digest(row.GetProperty("fingerprint"))));
        }

        var scope = native.GetProperty("implementationScope").GetString();
        if (scope is not ("project" or "selected_and_changed")) return null;
        return new(1, Digest(native.GetProperty("declarations")), Digest(native.GetProperty("implementations")), scope,
            Digest(native.GetProperty("preprocessor")), files.Values.OrderBy(file => file.file, StringComparer.Ordinal).ToArray(),
            procedures.ToArray(), native.GetProperty("proceduresTruncated").GetBoolean(), native.GetProperty("hashedBytes").GetInt64());
    }

    private static string Digest(JsonElement value) =>
        value.GetString() is { Length: 64 } digest && digest.All(Uri.IsHexDigit)
            ? digest : throw new InvalidOperationException("Invalid semantic edit digest.");

    internal static string? Environment(string referenceSettings, Observation? edit, SourceSnapshots.Entry[] referenceFiles,
        HashSet<string> activeDm, SourceSnapshots.Edge[] includes)
    {
        if (edit is null) return null;
        // Keep all paths, inactive DM bytes, configured inputs and active
        // resources. The parsed surface accounts for active DM contents.
        var structuralSources = referenceFiles.Select(file => activeDm.Contains(file.file)
            ? new SourceSnapshots.Entry(file.file, 0, "") : file);
        return SemanticDependencyIndex.Fingerprint(new {
            edit.version, referenceSettings, edit.declarations, edit.preprocessor, sources = structuralSources, includes
        });
    }

    internal static Selection? Compare(Baseline? baseline, string? environment, Observation? current,
        Dictionary<string, SourceSnapshots.Entry> currentSources, SourceSnapshots.Edge[] includes, string[] selected,
        string root, CancellationToken token)
    {
        if (baseline is null || current?.implementationScope != "selected_and_changed" || baseline.environment != environment)
            return null;
        var before = baseline.edit.files.ToDictionary(file => file.file, Paths);
        var after = current.files.ToDictionary(file => file.file, Paths);
        var changed = new HashSet<string>(Paths);
        foreach (var source in baseline.sources)
        {
            token.ThrowIfCancellationRequested();
            if (!currentSources.TryGetValue(source.file, out var observed)) return null;
            if (source.sha256 == observed.sha256) continue;
            // A changed physical DM file must have an observed body delta.
            if (!before.TryGetValue(source.file, out var oldBody) ||
                !after.TryGetValue(source.file, out var newBody) || oldBody.fingerprint == newBody.fingerprint)
                return null;
            changed.Add(source.file);
        }
        if (changed.Count == 0 || currentSources.Count != baseline.sources.Length) return null;

        var implementationChanges = new HashSet<string>(changed, Paths);
        foreach (var body in after)
            if (!before.TryGetValue(body.Key, out var old) || body.Value.fingerprint != old.fingerprint)
                implementationChanges.Add(body.Key);
        // Navigation replays includes for each file annotation pass.
        // Invalidate includers even if their own byte/AST digests match.
        var index = new SemanticDependencyIndex(includes, [], null, token);
        var (affected, truncated) = index.Trace(implementationChanges, token);
        if (truncated) return null;

        var restore = new List<int>();
        var restored = new List<string>();
        var invalidated = new List<string>();
        var includeFree = baseline.includeFreeShards.ToHashSet(Paths);
        for (int i = 0; i < selected.Length; i++)
        {
            var file = Path.GetRelativePath(root, selected[i]).Replace('\\', '/');
            if (implementationChanges.Contains(file) || affected.ContainsKey(file) ||
                !before.ContainsKey(file) || !after.ContainsKey(file) || !includeFree.Contains(file))
                invalidated.Add(file);
            else
            {
                restore.Add(i);
                restored.Add(file);
            }
        }

        var detailTruncated = current.proceduresTruncated || baseline.edit.proceduresTruncated;
        var freshProcedures = current.procedures.ToDictionary(p => p.symbolId, StringComparer.Ordinal);
        var changedProcedures = baseline.edit.procedures
            .Where(p => freshProcedures.GetValueOrDefault(p.symbolId)?.fingerprint != p.fingerprint).Select(p => p.symbolId);
        var files = Sample(implementationChanges.Order(StringComparer.Ordinal));
        var procedures = detailTruncated ? (items: Array.Empty<string>(), truncated: true) : Sample(changedProcedures);
        return new(restore.ToArray(), restored.ToArray(), invalidated.ToArray(), files.items, implementationChanges.Count,
            files.truncated, procedures.items, procedures.truncated);
    }

    private static (string[] items, bool truncated) Sample(IEnumerable<string> values)
    {
        var items = new List<string>();
        int bytes = 0;
        foreach (var value in values)
        {
            bytes += JsonSerializer.SerializeToUtf8Bytes(value).Length + 1;
            if (items.Count >= 100 || bytes > 32_000) return (items.ToArray(), true);
            items.Add(value);
        }
        return (items.ToArray(), false);
    }
}
