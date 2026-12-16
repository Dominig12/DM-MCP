using System.Text.Json;

// The graph response is already an owned JsonElement (GraphSession.Read
// clones its root). Keep its children alive by reference instead of
// serializing and parsing the entire environment for each host-side phase.
// Only the workspace gate's export workflow mutates this container.
internal sealed class SnapshotExport
{
    private readonly Dictionary<string,JsonElement> fields;
    internal SnapshotExport(JsonElement result)
        =>fields=result.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value,StringComparer.Ordinal);

    internal JsonElement GetProperty(string name)=>fields[name];
    internal bool TryGetProperty(string name,out JsonElement value)=>fields.TryGetValue(name,out value);
    internal void Set(string name,JsonElement value)=>fields[name]=value;
    internal void SetValue<T>(string name,T value)=>Set(name,JsonSerializer.SerializeToElement(value));
}
