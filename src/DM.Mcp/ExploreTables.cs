using System.Text.Encodings.Web;
using System.Text.Json;

// Lossless presentation only. Keep the original elements for subsequent queries.
internal static class ExploreTables
{
    private const int MaxDepth=24, MaxNodes=50_000, MaxRows=1024, MaxColumns=64;
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    // The original element means no tables were introduced. Fall back for the
    // entire payload on ambiguous keys, a reserved marker or excess complexity.
    internal static JsonElement Pack(JsonElement data,CancellationToken token)
    {
        int remaining=MaxNodes;
        bool accepted=Visit(data,0,ref remaining,token,out var result);
        token.ThrowIfCancellationRequested();
        return accepted?result:data;
    }

    private static bool Visit(JsonElement value,int depth,ref int remaining,CancellationToken token,out JsonElement result)
    {
        token.ThrowIfCancellationRequested();
        result=value;
        if(depth>MaxDepth||--remaining<0)return false;
        bool changed=false;
        if(value.ValueKind==JsonValueKind.Object)
        {
            if(value.GetPropertyCount()>remaining)return false;
            var fields=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
            foreach(var property in value.EnumerateObject())
            {
                if(property.NameEquals("$columns")||!Visit(property.Value,depth+1,ref remaining,token,out var child)||
                    !fields.TryAdd(property.Name,child))return false;
                changed|=!child.Equals(property.Value);
            }
            if(changed)result=JsonSerializer.SerializeToElement(fields,Json);
        }
        else if(value.ValueKind==JsonValueKind.Array)
        {
            int length=value.GetArrayLength();
            if(length>remaining)return false;
            var items=new JsonElement[length];
            bool objects=length is >=2 and <=MaxRows;
            int index=0;
            foreach(var item in value.EnumerateArray())
            {
                if(!Visit(item,depth+1,ref remaining,token,out var child))return false;
                objects&=item.ValueKind==JsonValueKind.Object;
                changed|=!child.Equals(item);
                items[index++]=child;
            }
            if(changed)result=JsonSerializer.SerializeToElement(items,Json);
            if(objects)result=Table(result,items,token);
        }
        return true;
    }

    private static JsonElement Table(JsonElement original,JsonElement[] items,CancellationToken token)
    {
        int width=items[0].GetPropertyCount();
        if(width is 0 or >MaxColumns)return original;
        var names=items[0].EnumerateObject().Select(p=>p.Name).ToArray();
        var positions=new Dictionary<string,int>(StringComparer.Ordinal);
        for(int j=0;j<width;j++)positions.Add(names[j],j);
        var rows=new JsonElement[items.Length][];
        var common=new string?[width];
        for(int i=0;i<items.Length;i++)
        {
            token.ThrowIfCancellationRequested();
            if(items[i].GetPropertyCount()!=width)return original;
            rows[i]=new JsonElement[width];
            foreach(var property in items[i].EnumerateObject())
            {
                // Unique keys were checked in Visit. Equal widths and membership
                // guarantee every column exists, including explicit nulls.
                if(!positions.TryGetValue(property.Name,out int j))return original;
                rows[i][j]=property.Value;
                // Keep distinct numeric spellings, even 1 vs 1.0 or -0 vs 0.
                if(i==0)common[j]=property.Value.GetRawText();
                else if(common[j]!=null&&common[j]!=property.Value.GetRawText())common[j]=null;
            }
        }
        var table=new Dictionary<string,object>{{"$columns",names},{"$rows",rows}};
        var best=JsonSerializer.SerializeToUtf8Bytes(table,Json);
        if(common.Any(v=>v!=null))
        {
            var varying=Enumerable.Range(0,width).Where(j=>common[j]==null).ToArray();
            table["$columns"]=varying.Select(j=>names[j]).ToArray();
            table["$shared"]=Enumerable.Range(0,width).Where(j=>common[j]!=null).ToDictionary(j=>names[j],j=>rows[0][j]);
            table["$rows"]=rows.Select(row=>varying.Select(j=>row[j]).ToArray()).ToArray();
            var shared=JsonSerializer.SerializeToUtf8Bytes(table,Json);
            if(shared.Length<best.Length)best=shared;
        }
        token.ThrowIfCancellationRequested();
        // Compare against the same encoding and the already packed child values.
        return best.Length<JsonSerializer.SerializeToUtf8Bytes(original,Json).Length?JsonElement.Parse(best):original;
    }
}
