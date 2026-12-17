internal sealed class CancellationObservingStream(Stream inner, CancellationTokenSource shutdown, long maxLineBytes):Stream
{
    internal const long DefaultMaxLineBytes=8L*1024*1024;
    internal static long ConfiguredMaxLineBytes()
    {
        var raw=Environment.GetEnvironmentVariable("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES");
        if(string.IsNullOrWhiteSpace(raw))return DefaultMaxLineBytes;
        if(!long.TryParse(raw,out var value)||value<1024||value>64L*1024*1024)
            throw new ArgumentException("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES must be an integer from 1024 to 67108864.");
        return value;
    }
    private long lineBytes;
    private void Signal()
    {
        try{if(!shutdown.IsCancellationRequested)shutdown.Cancel();}
        catch(ObjectDisposedException){}
    }
    private int Observe(ReadOnlySpan<byte> data,int read)
    {
        if(read==0){Signal();return 0;}
        for(int i=0;i<read;i++)
        {
            if(data[i]==(byte)'\n')lineBytes=0;
            else if(++lineBytes>maxLineBytes)
                throw new InvalidDataException("MCP input frame exceeds configured line limit.");
        }
        return read;
    }
    public override bool CanRead=>inner.CanRead;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override int Read(byte[] buffer,int offset,int count)
    {
        try{return Observe(buffer.AsSpan(offset,count),inner.Read(buffer,offset,count));}
        catch{Signal();throw;}
    }
    public override int Read(Span<byte> buffer)
    {
        try{return Observe(buffer,inner.Read(buffer));}
        catch{Signal();throw;}
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
    {
        try{var read=await inner.ReadAsync(buffer,cancellationToken);return Observe(buffer.Span,read);}
        catch{Signal();throw;}
    }
    public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken)
    {
        try{var read=await inner.ReadAsync(buffer,offset,count,cancellationToken);return Observe(buffer.AsSpan(offset,count),read);}
        catch{Signal();throw;}
    }
    public override void Flush(){}
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
