using System.Security.Cryptography;
using System.Text.Json;

internal sealed class SemanticDependencyIndex
{
    internal sealed record Edge(string dependent, string provider, string kind, string? dependentSymbol, string? providerSymbol);
    internal sealed record Evidence(int version, Edge[] edges, bool truncated, int excludedEdges, int unresolvedCalls);
    internal sealed record Reach(int distance, string changedProvider, Edge via);

    private const int Version = 1;
    private const int MaxEdges = 32_768 + 8 * 8_192;
    private static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        "inheritance", "member_owner", "field_override", "procedure_override", "dispatch_override_candidate",
        "call_exact", "call_candidate", "call_receiver", "resolved_reference"
    };

    private readonly Dictionary<string, List<Edge>> dependents = new(Paths);
    private readonly Dictionary<string, List<Edge>> providers = new(Paths);
    private readonly Dictionary<string, List<Edge>> symbolDependents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Edge>> symbolProviders = new(StringComparer.Ordinal);

    internal static string Fingerprint<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    internal static Evidence Capture(JsonElement parts, string root, Dictionary<string, SourceSnapshots.Entry> inventory,
        CancellationToken token)
    {
        var edges = new HashSet<Edge>();
        bool truncated = false;
        int excluded = 0, unresolved = 0;
        var paths = new Dictionary<string, string?>(Paths);
        string? TrackedPath(string? file)
        {
            if (file is null || !Path.IsPathFullyQualified(file)) return null;
            if (paths.TryGetValue(file, out var cached)) return cached;
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var result = inventory.GetValueOrDefault(relative)?.file;
            paths.Add(file, result);
            return result;
        }

        foreach (var part in parts.EnumerateArray())
        {
            truncated |= part.GetProperty("truncated").GetBoolean();
            unresolved = checked(unresolved + part.GetProperty("unresolvedCalls").GetInt32());
            foreach (var raw in part.GetProperty("edges").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var dependent = TrackedPath(raw.GetProperty("dependent").GetString());
                var provider = TrackedPath(raw.GetProperty("provider").GetString());
                if (dependent is null || provider is null)
                {
                    excluded++;
                    continue;
                }
                var edge = new Edge(dependent, provider, raw.GetProperty("kind").GetString()!,
                    raw.GetProperty("dependentSymbol").GetString(), raw.GetProperty("providerSymbol").GetString());
                if (!Valid(edge, inventory)) throw new InvalidOperationException("Invalid semantic dependency edge from native worker.");
                if (edges.Count >= MaxEdges)
                {
                    truncated = true;
                    break;
                }
                edges.Add(edge);
            }
        }

        var ordered = edges.OrderBy(e => e.dependent, StringComparer.Ordinal).ThenBy(e => e.provider, StringComparer.Ordinal)
            .ThenBy(e => e.kind, StringComparer.Ordinal).ThenBy(e => e.dependentSymbol, StringComparer.Ordinal)
            .ThenBy(e => e.providerSymbol, StringComparer.Ordinal).ToArray();
        return new(Version, ordered, truncated, excluded, unresolved);
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 16_384 };

    private static bool Valid(Edge edge, Dictionary<string, SourceSnapshots.Entry> inventory) =>
        Kinds.Contains(edge.kind) && edge.dependent is not null && edge.provider is not null &&
        inventory.ContainsKey(edge.dependent) && inventory.ContainsKey(edge.provider) &&
        ValidId(edge.providerSymbol) && (edge.dependentSymbol is null || ValidId(edge.dependentSymbol));

    internal static Evidence Read(JsonElement evidence, string? expectedFingerprint,
        Dictionary<string, SourceSnapshots.Entry> inventory, CancellationToken token)
    {
        if (evidence.GetProperty("edges").GetArrayLength() > MaxEdges)
            throw new InvalidOperationException("Semantic dependency index exceeds edge limit.");
        var saved = evidence.Deserialize<Evidence>() ?? throw new InvalidOperationException("Missing dependency index.");
        if (saved.version != Version || saved.excludedEdges < 0 || saved.unresolvedCalls < 0 ||
            Fingerprint(saved) != expectedFingerprint)
            throw new InvalidOperationException("Semantic dependency index version or fingerprint mismatch.");
        var seen = new HashSet<Edge>();
        foreach (var edge in saved.edges)
        {
            token.ThrowIfCancellationRequested();
            if (edge is null || !Valid(edge, inventory) || !seen.Add(edge))
                throw new InvalidOperationException("Invalid or duplicate saved semantic dependency edge.");
        }
        return saved;
    }

    internal SemanticDependencyIndex(SourceSnapshots.Edge[] includes, SourceSnapshots.Edge[] macros,
        Evidence? semantic, CancellationToken token)
    {
        foreach (var include in includes)
            Add(new(include.from, include.to, "include", null, null), token);
        foreach (var macro in macros)
            Add(new(macro.to, macro.from, "macro", null, null), token);
        if (semantic is not null)
            foreach (var edge in semantic.edges)
                Add(edge, token);
    }

    private void Add(Edge edge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Append(dependents, edge.provider, edge);
        Append(providers, edge.dependent, edge);
        if (edge.providerSymbol is not null) Append(symbolDependents, edge.providerSymbol, edge);
        if (edge.dependentSymbol is not null) Append(symbolProviders, edge.dependentSymbol, edge);
    }

    private static void Append(Dictionary<string, List<Edge>> index, string key, Edge edge)
    {
        if (!index.TryGetValue(key, out var list)) index.Add(key, list = []);
        list.Add(edge);
    }

    internal IReadOnlyList<Edge> Lookup(string key, bool symbol, bool reverse)
    {
        var index = symbol ? (reverse ? symbolDependents : symbolProviders) : (reverse ? dependents : providers);
        return index.TryGetValue(key, out var matches) ? matches : Array.Empty<Edge>();
    }

    internal (Dictionary<string, Reach> affected, bool truncated) Trace(HashSet<string> changed, CancellationToken token)
    {
        var seen = new HashSet<string>(changed, Paths);
        var affected = new Dictionary<string, Reach>(Paths);
        var pending = new Queue<(string file, string seed, int distance)>(
            changed.Order(StringComparer.Ordinal).Select(file => (file, file, 0)));
        int work = 0;
        while (pending.TryDequeue(out var item))
        {
            token.ThrowIfCancellationRequested();
            foreach (var edge in Lookup(item.file, symbol: false, reverse: true))
            {
                if (++work > 200_000) return (affected, true);
                if (!seen.Add(edge.dependent)) continue;
                if (seen.Count > 100_000) return (affected, true);
                affected.Add(edge.dependent, new(item.distance + 1, item.seed, edge));
                pending.Enqueue((edge.dependent, item.seed, item.distance + 1));
            }
        }
        return (affected, false);
    }
}
