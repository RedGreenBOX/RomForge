// Count synchronous reads without changing the backing fixture.
internal sealed class CountingImageStream(byte[] data):MemoryStream(data,false)
{
    internal int ReadCalls {get;private set;}
    public override int Read(Span<byte> buffer){ReadCalls++;return base.Read(buffer);}
    public override int Read(byte[] buffer,int offset,int count){ReadCalls++;return base.Read(buffer,offset,count);}
}
