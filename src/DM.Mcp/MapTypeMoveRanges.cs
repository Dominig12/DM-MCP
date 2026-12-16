using System.Text;
using System.Text.Json;

// Physical dictionary paths only. Byte offsets refer to the original
// fingerprinted file, including its BOM and original line endings.
internal static class MapTypeMoveRanges
{
    private const int MaxBytes=4*1024*1024,MaxEntries=8192,MaxPrefabs=100_000;
    private sealed record Span(int start,int end);
    private sealed record Prefab(int start,int end,string path,bool hasOverrides,Dictionary<string,Span> values);
    private sealed class Scanner(byte[] bytes)
    {
        private int at=bytes.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf})?3:0;
        private int prefabs;
        internal int Prefabs=>prefabs;
        private bool Is(byte b)=>at<bytes.Length&&bytes[at]==b;
        private bool Pair(byte a,byte b)=>at+1<bytes.Length&&bytes[at]==a&&bytes[at+1]==b;
        private static bool Letter(byte b)=>(b>='a'&&b<='z')||(b>='A'&&b<='Z');
        private static bool Identifier(byte b)=>Letter(b)||(b>='0'&&b<='9')||b=='_';
        private static void Fail()=>throw new InvalidOperationException("Unsupported or ambiguous physical map dictionary syntax.");
        private void Space()
        {
            while(at<bytes.Length)
            {
                if(bytes[at] is 9 or 10 or 13 or 32){at++;continue;}
                if(Pair((byte)'/',(byte)'/')){while(at<bytes.Length&&!Is(10))at++;continue;}
                if(Pair((byte)'/',(byte)'*'))
                {
                    at+=2;
                    while(at+1<bytes.Length&&!Pair((byte)'*',(byte)'/'))at++;
                    if(!Pair((byte)'*',(byte)'/'))Fail();
                    at+=2;continue;
                }
                break;
            }
        }
        private void Take(byte b){Space();if(!Is(b))Fail();at++;}
        private void Quote(byte quote)
        {
            at++;
            while(at<bytes.Length)
            {
                var b=bytes[at++];
                if(b==quote)return;
                if(b=='\\'){if(at>=bytes.Length)Fail();at++;}
            }
            Fail();
        }
        private Dictionary<string,Span> Overrides()
        {
            Take((byte)'{');
            var values=new Dictionary<string,Span>(StringComparer.Ordinal);
            int depth=1,parens=0,entryStart=at;
            void Record(int end)
            {
                // Capture only simple identifier assignments. Other syntax
                // remains opaque; an entry count mismatch rejects ranges.
                int a=entryStart;
                while(a<end&&bytes[a] is 9 or 10 or 13 or 32)a++;
                if(a==end)return;
                int begin=a;
                if(!(Letter(bytes[a])||bytes[a]=='_'))return;
                while(a<end&&Identifier(bytes[a]))a++;
                string name=Encoding.ASCII.GetString(bytes,begin,a-begin);
                while(a<end&&bytes[a] is 9 or 10 or 13 or 32)a++;
                if(a==end||bytes[a++]!='=')return;
                if(!values.TryAdd(name,new(a,end)))Fail();
            }
            while(at<bytes.Length)
            {
                Space();
                if(at>=bytes.Length)break;
                if(Is((byte)'"')||Is((byte)'\'')){Quote(bytes[at]);continue;}
                if(Is((byte)'{')){if(++depth>32)Fail();}
                else if(Is((byte)'}'))
                {
                    if(--depth==0){if(parens!=0)Fail();Record(at);at++;return values;}
                }
                else if(Is((byte)'(')){if(++parens>32)Fail();}
                else if(Is((byte)')')){if(--parens<0)Fail();}
                else if(Is((byte)';')&&depth==1&&parens==0){Record(at);entryStart=at+1;}
                at++;
            }
            Fail();return values;
        }
        private Prefab ReadPrefab()
        {
            Space();int start=at,segments=0;
            while(Is((byte)'/'))
            {
                at++;
                if(at>=bytes.Length||!(Letter(bytes[at])||bytes[at]=='_')||++segments>64)Fail();
                int begin=at++;
                while(at<bytes.Length&&Identifier(bytes[at]))at++;
                if(at-begin>128)Fail();
            }
            if(at==start||at-start>1024)Fail();
            int end=at;
            var path=Encoding.ASCII.GetString(bytes,start,end-start);
            Space();
            bool overrides=Is((byte)'{');
            var values=overrides?Overrides():new Dictionary<string,Span>(StringComparer.Ordinal);
            if(++prefabs>MaxPrefabs)Fail();
            return new(start,end,path,overrides,values);
        }
        internal Dictionary<string,List<Prefab>> ReadDictionary()
        {
            var entries=new Dictionary<string,List<Prefab>>(StringComparer.Ordinal);
            Space();
            while(Is((byte)'"'))
            {
                at++;int start=at;
                while(at<bytes.Length&&Letter(bytes[at]))at++;
                if(at-start is <1 or >3||!Is((byte)'"'))Fail();
                var key=Encoding.ASCII.GetString(bytes,start,at-start);
                at++;Take((byte)'=');Take((byte)'(');
                var items=new List<Prefab>();
                while(true)
                {
                    items.Add(ReadPrefab());Space();
                    if(Is((byte)')')){at++;break;}
                    Take((byte)',');
                }
                if(entries.Count>=MaxEntries||!entries.TryAdd(key,items))Fail();
                Space();
            }
            // Native parser validates tile blocks. Never scan quoted key
            // streams as dictionary paths.
            if(entries.Count==0||!Is((byte)'('))Fail();
            return entries;
        }
    }
    private static Span[]? LiteralRanges(byte[] bytes,Span value,JsonElement shape,string wanted)
    {
        int at=value.start,nodes=0;
        var result=new List<Span>();
        void Space(){while(at<value.end&&bytes[at] is 9 or 10 or 13 or 32)at++;}
        bool Take(byte b){Space();if(at>=value.end||bytes[at]!=b)return false;at++;return true;}
        bool Match(JsonElement node,int depth)
        {
            if(depth>8||++nodes>32)return false;
            Space();
            if(node.ValueKind==JsonValueKind.String)
            {
                string literal=node.GetString()!;
                var data=Encoding.ASCII.GetBytes(literal);
                if(data.Length>value.end-at||!bytes.AsSpan(at,data.Length).SequenceEqual(data))return false;
                int start=at;at+=data.Length;
                if(literal==wanted)result.Add(new(start,at));
                return true;
            }
            if(node.ValueKind!=JsonValueKind.Array||value.end-at<5||!bytes.AsSpan(at,5).SequenceEqual("list("u8))return false;
            at+=5;bool first=true;
            foreach(var child in node.EnumerateArray())
            {
                if(!first&&!Take((byte)','))return false;
                if(child.ValueKind==JsonValueKind.Object)
                {
                    if(!Match(child.GetProperty("key"),depth+1)||!Take((byte)'=')||!Match(child.GetProperty("value"),depth+1))return false;
                }
                else if(!Match(child,depth+1))return false;
                first=false;
            }
            return Take((byte)')');
        }
        if(!Match(shape,0))return null;
        Space();
        return at==value.end&&result.Count is >0 and <=16?result.ToArray():null;
    }
    internal static object Review(string reason,int rows)=>new {status="review_only",reason,verified=0,reviewOnly=rows,
        items=Array.Empty<object>(),complete=false,safeToApply=false,writesPerformed=false};
    internal static async Task<object> Inspect(string full,string hash,JsonElement map,Dictionary<string,bool> known,CancellationToken token)
    {
        var rows=map.GetProperty("references").GetProperty("items").EnumerateArray().ToArray();
        bool overrideValues=map.TryGetProperty("referenceKind",out var kind)&&kind.GetString()=="override_values";
        try
        {
            await using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(stream.Length>MaxBytes)return Review("map_source_size_limit",rows.Length);
            var bytes=new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes,token);
            if(stream.ReadByte()!=-1||RefactoringText.Hash(bytes)!=hash)
                return Review("map_source_hash_mismatch",rows.Length);
            var scanner=new Scanner(bytes);
            var entries=scanner.ReadDictionary();
            if(entries.Count!=map.GetProperty("dictionaryEntries").GetInt32()||
                (!map.GetProperty("scanLimited").GetBoolean()&&scanner.Prefabs!=map.GetProperty("prefabsInspected").GetInt32()))
                return Review("physical_dictionary_shape_mismatch",rows.Length);
            var items=new List<object>();int verified=0;
            for(int i=0;i<rows.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                var row=rows[i];
                var key=row.GetProperty("key").GetString()!;
                var index=row.GetProperty("prefabIndex").GetInt32();
                var path=row.GetProperty("path").GetString()!;
                var target=row.GetProperty("projectedPath").GetString()!;
                if(!known.TryGetValue(path,out var resolved)||!resolved||
                    !entries.TryGetValue(key,out var prefabs)||prefabs.Count!=row.GetProperty("prefabsInEntry").GetInt32()||
                    index<0||index>=prefabs.Count||
                    prefabs[index].path!=(overrideValues?row.GetProperty("prefabPath").GetString():path)||
                    (overrideValues?!prefabs[index].hasOverrides:prefabs[index].hasOverrides!=row.GetProperty("requiresOverrideReview").GetBoolean()))
                {items.Add(new {pageIndex=i,status="review_only",reason="native_prefab_identity_not_verified"});continue;}
                var candidate=prefabs[index];
                if(overrideValues)
                {
                    var name=row.GetProperty("overrideName").GetString()!;
                    if(row.GetProperty("kind").GetString()!="constant_typepath"||
                        candidate.values.Count!=row.GetProperty("overrideCount").GetInt32()||
                        !candidate.values.TryGetValue(name,out var span)||
                        LiteralRanges(bytes,span,row.GetProperty("literalPathShape"),path) is not Span[] matches)
                    {items.Add(new {pageIndex=i,status="review_only",reason="unsupported_or_ambiguous_override_literal"});continue;}
                    var first=matches[0];
                    items.Add(new {pageIndex=i,status="verified_source_candidate",key,prefabIndex=index,overrideName=name,sha256=hash,
                        startByte=first.start,endByteExclusive=first.end,expectedText=path,newText=target,automaticEdit=false,
                        additionalRanges=matches.Skip(1).Select(s=>new {startByte=s.start,endByteExclusive=s.end,expectedText=path,newText=target,sha256=hash}).ToArray()});
                }
                else items.Add(new {pageIndex=i,status="verified_source_candidate",key,prefabIndex=index,sha256=hash,
                    startByte=candidate.start,endByteExclusive=candidate.end,expectedText=path,newText=target,
                    automaticEdit=false});
                verified++;
            }
            return new {status="bounded_map_source_ranges",verified,reviewOnly=rows.Length-verified,items,
                complete=false,safeToApply=false,writesPerformed=false,offsetUnit="zero_based_bytes",
                coverage=overrideValues?"Exact pure literal override paths and nested list leaves, reconciled with native key/index/name, complete literal shape, entry counts and hash. Strings and other expressions are not edited.":
                    "Exact dictionary prefab paths only, confirmed by parsed dictionary key, index, entry size, path and hash. Override contents and tile streams are not edited."};
        }
        catch(Exception e) when(e is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {return Review(e.Message,rows.Length);}
    }
}
