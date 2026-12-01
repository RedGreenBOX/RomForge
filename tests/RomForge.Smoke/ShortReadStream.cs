// Deliberately return partial reads even when additional bytes remain.
internal sealed class ShortReadStream(byte[] data):Stream
{
    private readonly MemoryStream inner=new(data,false);
    public override bool CanRead=>inner.CanRead;
    public override bool CanSeek=>inner.CanSeek;
    public override bool CanWrite=>false;
    public override long Length=>inner.Length;
    public override long Position{get=>inner.Position;set=>inner.Position=value;}
    public override int Read(Span<byte> buffer)=>inner.Read(buffer[..Math.Min(buffer.Length,4093)]);
    public override int Read(byte[] buffer,int offset,int count)=>inner.Read(buffer,offset,Math.Min(count,4093));
    public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
    {token.ThrowIfCancellationRequested();return ValueTask.FromResult(Read(buffer.Span));}
    public override long Seek(long offset,SeekOrigin origin)=>inner.Seek(offset,origin);
    public override void Flush(){}
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing){if(disposing)inner.Dispose();base.Dispose(disposing);}
}
