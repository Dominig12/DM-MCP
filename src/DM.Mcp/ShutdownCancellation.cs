internal sealed class CancellationObservingStream(Stream inner, CancellationTokenSource shutdown):Stream
{
    private void Signal()
    {
        try{if(!shutdown.IsCancellationRequested)shutdown.Cancel();}
        catch(ObjectDisposedException){}
    }
    private int Observe(int read)
    {
        if(read==0)Signal();
        return read;
    }
    public override bool CanRead=>inner.CanRead;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override int Read(byte[] buffer,int offset,int count)
    {
        try{return Observe(inner.Read(buffer,offset,count));}
        catch{Signal();throw;}
    }
    public override int Read(Span<byte> buffer)
    {
        try{return Observe(inner.Read(buffer));}
        catch{Signal();throw;}
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
    {
        try{return Observe(await inner.ReadAsync(buffer,cancellationToken));}
        catch{Signal();throw;}
    }
    public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken)
    {
        try{return Observe(await inner.ReadAsync(buffer,offset,count,cancellationToken));}
        catch{Signal();throw;}
    }
    public override void Flush(){}
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
