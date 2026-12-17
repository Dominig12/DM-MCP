using System.Buffers;
using System.Text.Json;

// Newline-delimited UTF-8 JSON, shared by tree and resource workers.
// A frame must end with LF; CRLF is accepted by the JSON parser.
internal sealed class NativeJsonFrames(Stream input,Stream output,int maxFrameBytes=32*1024*1024)
{
    private static readonly byte[] Terminator=[(byte)'\n'];
    private readonly byte[] readBuffer=new byte[16*1024];
    private int start,end;
    private long requestBytes,responseBytes,queryCount;
    private string? poisoned;
    internal object Traffic()=>new {queryCount,requestBytes,responseBytes,maxFrameBytes};
    private void Poison(string reason)=>poisoned??=reason;
    private void ThrowIfPoisoned()
    {
        if(poisoned is not null)
            throw new InvalidOperationException("Native JSON frame stream is unusable after a previous failure: "+poisoned);
    }

    internal async Task<JsonElement> Read(CancellationToken token)
    {
        ThrowIfPoisoned();
        ArrayBufferWriter<byte>? frame=null;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            if(start==end)
            {
                start=0;
                end=await input.ReadAsync(readBuffer.AsMemory(),token);
                if(end==0)
                {
                    if(frame is not null)Poison("truncated JSON frame at end of stream.");
                    throw new EndOfStreamException("Native worker exited before a complete JSON frame.");
                }
            }
            int newline=Array.IndexOf(readBuffer,(byte)'\n',start,end-start);
            int length=(newline<0?end:newline)-start;
            if(length>maxFrameBytes-(frame?.WrittenCount??0))
            {
                Poison("JSON frame exceeded the configured byte limit.");
                throw new InvalidDataException("Native worker JSON response exceeds frame limit.");
            }
            if(newline>=0&&frame is null)
            {
                // Most responses fit in a single buffer: no accumulation.
                JsonElement value;
                try
                {
                    using var doc=JsonDocument.Parse(readBuffer.AsMemory(start,length));
                    value=doc.RootElement.Clone();
                }
                catch(JsonException)
                {
                    Poison("malformed JSON frame.");
                    throw;
                }
                responseBytes+=length;
                start=newline+1;
                return value;
            }
            frame??=new ArrayBufferWriter<byte>();
            frame.Write(readBuffer.AsSpan(start,length));
            start=newline<0?end:newline+1;
            if(newline>=0)
            {
                JsonElement value;
                try
                {
                    using var doc=JsonDocument.Parse(frame.WrittenMemory);
                    value=doc.RootElement.Clone();
                }
                catch(JsonException)
                {
                    Poison("malformed JSON frame.");
                    throw;
                }
                responseBytes+=frame.WrittenCount;
                return value;
            }
        }
    }

    internal async Task Write(object args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ThrowIfPoisoned();
        var request=JsonSerializer.SerializeToUtf8Bytes(args);
        if(request.Length>maxFrameBytes)throw new InvalidDataException("Native worker JSON request exceeds frame limit.");
        try
        {
            await output.WriteAsync(request.AsMemory(),token);
            await output.WriteAsync(Terminator.AsMemory(),token);
            await output.FlushAsync(token);
        }
        catch
        {
            Poison("request write failed and the output frame stream may be partial.");
            throw;
        }
        queryCount++;
        requestBytes+=request.Length;
    }
}
