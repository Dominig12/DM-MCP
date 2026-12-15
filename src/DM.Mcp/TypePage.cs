using System.Text.Json;

internal static class TypePage
{
    // Keep the existing type object contract, including direct array fields.
    // Each collection has its own cursor; do not turn structured data into text previews.
    public static string Render(JsonElement value, int childrenOffset, int varsOffset, int procsOffset, int limit, long revision)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Unexpected object tree response.");
        var result = new Dictionary<string, object?>();
        var pages = new Dictionary<string, object>();
        var offsets = new Dictionary<string, int> { ["children"] = childrenOffset, ["vars"] = varsOffset, ["procs"] = procsOffset };
        var truncated = false;
        foreach (var prop in value.EnumerateObject())
        {
            if (!offsets.TryGetValue(prop.Name, out var offset) || prop.Value.ValueKind != JsonValueKind.Array)
            {
                result[prop.Name] = prop.Value;
                continue;
            }
            offset = Math.Clamp(offset, 0, prop.Value.GetArrayLength());
            var items = new List<JsonElement>();
            var chars = 0;
            foreach (var item in prop.Value.EnumerateArray().Skip(offset).Take(limit))
            {
                // Compact placeholders are supplied by SpacemanDMM. Preserve
                // the entire item; signal explicitly if one item is too large.
                var size = item.GetRawText().Length;
                if (chars + size > 10000) break;
                chars += size;
                items.Add(item);
            }
            var total = prop.Value.GetArrayLength();
            var end = offset + items.Count;
            var oversized = items.Count == 0 && offset < total;
            pages[prop.Name] = new { total, offset, returned = items.Count,
                nextOffset = end < total && !oversized ? (int?)end : null, oversizedItem = oversized };
            truncated |= offset > 0 || end < total;
            result[prop.Name] = items;
        }
        result["pages"] = pages;
        result["truncated"] = truncated;
        result["revision"] = revision;
        return JsonSerializer.Serialize(result);
    }
}
