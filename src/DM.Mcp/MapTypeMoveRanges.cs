using System.Text;
using System.Text.Json;

// Physical dictionary paths only. Byte offsets refer to the original
// fingerprinted file, including its BOM and original line endings.
internal static class MapTypeMoveRanges
{
    private const int MaxBytes=4*1024*1024,MaxEntries=8192,MaxPrefabs=100_000;
    private sealed record Prefab(int start,int end,string path,bool hasOverrides);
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
        private void Overrides()
        {
            Take((byte)'{');
            int depth=1;
            while(at<bytes.Length)
            {
                Space();
                if(at>=bytes.Length)break;
                if(Is((byte)'"')||Is((byte)'\'')){Quote(bytes[at]);continue;}
                if(Is((byte)'{')){if(++depth>32)Fail();}
                else if(Is((byte)'}')){if(--depth==0){at++;return;}}
                at++;
            }
            Fail();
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
            if(overrides)Overrides();
            if(++prefabs>MaxPrefabs)Fail();
            return new(start,end,path,overrides);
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
    internal static object Review(string reason,int rows)=>new {status="review_only",reason,verified=0,reviewOnly=rows,
        items=Array.Empty<object>(),complete=false,safeToApply=false,writesPerformed=false};
    internal static async Task<object> Inspect(string full,string hash,JsonElement map,Dictionary<string,bool> known,CancellationToken token)
    {
        var rows=map.GetProperty("references").GetProperty("items").EnumerateArray().ToArray();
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
                    index<0||index>=prefabs.Count||prefabs[index].path!=path||
                    prefabs[index].hasOverrides!=row.GetProperty("requiresOverrideReview").GetBoolean())
                {items.Add(new {pageIndex=i,status="review_only",reason="native_prefab_identity_not_verified"});continue;}
                var candidate=prefabs[index];
                items.Add(new {pageIndex=i,status="verified_source_candidate",key,prefabIndex=index,sha256=hash,
                    startByte=candidate.start,endByteExclusive=candidate.end,expectedText=path,newText=target,
                    automaticEdit=false});
                verified++;
            }
            return new {status="bounded_map_source_ranges",verified,reviewOnly=rows.Length-verified,items,
                complete=false,safeToApply=false,writesPerformed=false,offsetUnit="zero_based_bytes",
                coverage="Exact dictionary prefab paths only, confirmed by parsed dictionary key, index, entry size, path and hash. Override contents and tile streams are not edited."};
        }
        catch(Exception e) when(e is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {return Review(e.Message,rows.Length);}
    }
}
