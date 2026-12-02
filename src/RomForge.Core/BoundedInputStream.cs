namespace RomForge.Core;

// Read-only seekable window over a caller-owned stable stream.
internal sealed class BoundedInputStream:Stream
{
    private readonly Stream source;
    private readonly long start,length;
    private readonly CancellationToken token;
    private long position;
    private bool disposed;
    internal BoundedInputStream(Stream source,long start,long length,CancellationToken token)
    {
        if(!source.CanRead||!source.CanSeek||start<0||length<0||
            start>source.Length||length>source.Length-start)
            throw new InvalidDataException("Invalid bounded input range.");
        token.ThrowIfCancellationRequested();
        this.source=source;this.start=start;this.length=length;this.token=token;
    }
    private void Check()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        token.ThrowIfCancellationRequested();
    }
    public override bool CanRead=>!disposed;
    public override bool CanSeek=>!disposed;
    public override bool CanWrite=>false;
    public override long Length{get{Check();return length;}}
    public override long Position
    {
        get{Check();return position;}
        set
        {
            Check();
            if(value<0||value>length)throw new IOException("Seek outside bounded input.");
            position=value;
        }
    }
    public override int Read(Span<byte> buffer)
    {
        Check();
        int count=(int)Math.Min(buffer.Length,length-position);
        if(count==0)return 0;
        source.Position=start+position;
        int n=source.Read(buffer[..count]);
        if(n==0)throw new EndOfStreamException("Truncated bounded input.");
        position+=n;return n;
    }
    public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
    public override int ReadByte()
    {
        Span<byte> value=stackalloc byte[1];
        return Read(value)==0?-1:value[0];
    }
    public override long Seek(long offset,SeekOrigin origin)
    {
        Check();
        long basis=origin switch{SeekOrigin.Begin=>0,SeekOrigin.Current=>position,SeekOrigin.End=>length,
            _=>throw new ArgumentOutOfRangeException(nameof(origin))};
        if(offset< -basis||offset>length-basis)throw new IOException("Seek outside bounded input.");
        Position=basis+offset;return position;
    }
    public override void Flush(){Check();}
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing){disposed=true;base.Dispose(disposing);}
}
