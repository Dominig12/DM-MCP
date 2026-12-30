using System.Text.Encodings.Web;
using System.Text.Json;

internal static class ExploreTablesTests
{
    private static readonly JsonSerializerOptions Json=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private static void Check(bool condition,string message)
    {
        if(!condition)throw new Exception(message);
    }

    private static JsonElement Packed(JsonElement input)
    {
        var packed=ExploreTables.Pack(input,default);
        Check(!packed.Equals(input),"Expected a distinct packed element");
        Check(JsonSerializer.SerializeToUtf8Bytes(packed,Json).Length<JsonSerializer.SerializeToUtf8Bytes(input,Json).Length,
            "Packing did not save bytes");
        return packed;
    }

    private static void Unchanged(JsonElement input,string scenario)
        =>Check(ExploreTables.Pack(input,default).Equals(input),"Expected original element for "+scenario);

    private static JsonElement Rows(int count,int width=1)=>JsonSerializer.SerializeToElement(
        Enumerable.Range(0,count).Select(i=>Enumerable.Range(0,width).ToDictionary(j=>"longColumnName"+j,j=>i+j)));

    // Put a profitable table before the problematic sibling. A partial fallback
    // would leave the caller unable to distinguish user content from markers.
    private static JsonElement WithSibling(string sibling)
        =>JsonElement.Parse($$"""{"items":{{Rows(4).GetRawText()}},"other":{{sibling}}}""");

    internal static void Run()
    {
        var source=JsonElement.Parse("""
            [{"file":"источник/длинное_имя.dm","one":1,"zero":-0,"value":null,"nullable":null},
             {"zero":0,"one":1.0,"nullable":null,"file":"источник/длинное_имя.dm","value":42},
             {"file":"источник/длинное_имя.dm","one":1,"zero":-0,"value":null,"nullable":null}]
            """);
        var table=Packed(source);
        Check(table.GetProperty("$columns").EnumerateArray().Select(k=>k.GetString()).SequenceEqual(["one","zero","value"]),
            "Different order or numeric spellings changed the columns");
        var common=table.GetProperty("$shared");
        Check(common.GetProperty("file").GetString()=="источник/длинное_имя.dm"&&
            common.GetProperty("nullable").ValueKind==JsonValueKind.Null,"Lost shared Unicode or null");
        var rows=table.GetProperty("$rows");
        Check(rows.GetArrayLength()==3&&rows[0].GetRawText()=="[1,-0,null]"&&rows[1].GetRawText()=="[1.0,0,42]"&&
            rows[2].GetRawText()=="[1,-0,null]","Lost null, duplicate row, numeric spelling or field order");

        var nested=Packed(JsonSerializer.SerializeToElement(new {complete=false,items=Enumerable.Range(0,4)
            .Select(i=>new {repeated=Rows(5),varying=Rows(4+i)})}));
        var items=nested.GetProperty("items");
        Check(!nested.GetProperty("complete").GetBoolean()&&
            items.GetProperty("$shared").GetProperty("repeated").GetProperty("$rows").GetArrayLength()==5&&
            items.GetProperty("$rows")[2][0].GetProperty("$rows")[5][0].GetInt32()==5,"Nested tables or metadata lost");
        var identical=Packed(JsonSerializer.SerializeToElement(Enumerable.Repeat(new {file="same/long/path.dm"},8)));
        Check(identical.GetProperty("$columns").GetArrayLength()==0&&identical.GetProperty("$rows").GetArrayLength()==8&&
            identical.GetProperty("$rows").EnumerateArray().All(row=>row.GetArrayLength()==0),"All-shared rows lost multiplicity");

        Unchanged(WithSibling("""[{"id":1,"id":2}]"""),"duplicate property names");
        Unchanged(WithSibling("""[{"\u0024columns":[]}]"""),"escaped marker collision");
        Unchanged(JsonElement.Parse("""[{"a":1},{"a":2}]"""),"unprofitable table");
        Unchanged(JsonElement.Parse("""[{"veryLongCommonProperty":null},{"veryLongCommonProperty":null},{}]"""),"missing vs null");
        Unchanged(JsonElement.Parse("""[{"veryLongCommonProperty":1},{"veryLongCommonProperty":2},{"differentProperty":3}]"""),"equal-width mismatched keys");
        Unchanged(JsonElement.Parse("""[{"veryLongCommonProperty":1},{"veryLongCommonProperty":2},null]"""),"mixed row kinds");

        Packed(Rows(1024));
        Unchanged(Rows(1025),"row limit");
        Packed(Rows(4,64));
        Unchanged(Rows(4,65),"column limit");
        static string Nested(int n)=>new string('[',n)+"null"+new string(']',n);
        Packed(WithSibling(Nested(23)));
        Unchanged(WithSibling(Nested(24)),"depth limit");
        // Root, items array, four objects, four values and sibling array cost 11 nodes.
        Packed(WithSibling(JsonSerializer.Serialize(new int[50_000-11])));
        Unchanged(WithSibling(JsonSerializer.Serialize(new int[50_000-10])),"node limit");
        try{ExploreTables.Pack(source,new CancellationToken(true));throw new Exception("Ignored cancelled packing");}
        catch(OperationCanceledException){}
        Console.WriteLine("Explore table regression checks passed.");
    }
}
