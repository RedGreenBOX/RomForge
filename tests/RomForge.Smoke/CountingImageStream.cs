// Count synchronous reads once per call. Composition avoids MemoryStream's
// derived-type Span overload forwarding into the virtual array overload.
internal sealed class CountingImageStream(byte[] data):Stream
{
    private readonly MemoryStream inner=new(data,false);
    internal int ReadCalls {get;private set;}
    public override bool CanRead=>inner.CanRead;
    public override bool CanSeek=>inner.CanSeek;
    public override bool CanWrite=>false;
    public override long Length=>inner.Length;
    public override long Position{get=>inner.Position;set=>inner.Position=value;}
    public override int Read(Span<byte> buffer){ReadCalls++;return inner.Read(buffer);}
    public override int Read(byte[] buffer,int offset,int count){ReadCalls++;return inner.Read(buffer,offset,count);}
    public override long Seek(long offset,SeekOrigin origin)=>inner.Seek(offset,origin);
    public override void Flush(){}
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if(disposing)inner.Dispose();
        base.Dispose(disposing);
    }
}
