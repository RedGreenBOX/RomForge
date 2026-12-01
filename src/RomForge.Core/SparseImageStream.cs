using System.Buffers;
using System.Buffers.Binary;

namespace RomForge.Core;

/// <summary>Verified, read-only virtual RAW view over a stable seekable Android sparse source.
/// Construction validates the entire stream, including all CRCs. Not thread-safe.</summary>
public sealed class SparseImageStream : Stream
{
    private const int BufferSize=1024*1024,MaxIndexedChunks=1_000_000;
    private const ushort Raw=0xcac1,Fill=0xcac2,Hole=0xcac3,Crc=0xcac4;
    private readonly record struct Chunk(long Start,long End,long Source,uint Pattern,ushort Type);
    private readonly Stream input;
    private readonly List<Chunk> chunks;
    private readonly long length;
    private readonly bool leaveOpen;
    private CancellationToken token;
    private long position;
    private bool disposed;

    private SparseImageStream(Stream input,List<Chunk> chunks,long length,uint crc,bool leaveOpen,CancellationToken token)
    {this.input=input;this.chunks=chunks;this.length=length;Crc32=crc;this.leaveOpen=leaveOpen;this.token=token;}

    // A session owns this stream and replaces its token only between sequential calls.
    internal void SetReadCancellation(CancellationToken cancellationToken){Check();token=cancellationToken;}
    public uint Crc32{get;}
    public int IndexedChunks=>chunks.Count;
    public static SparseImageStream Open(Stream source,long maxOutputBytes,CancellationToken token=default,bool leaveOpen=false)
    {
        ArgumentNullException.ThrowIfNull(source);
        if(!source.CanRead||!source.CanSeek||source.Position!=0||maxOutputBytes<0)
            throw new ArgumentException("Seekable sparse source at position zero and nonnegative limit required.");
        try{return Parse(source,maxOutputBytes,token,leaveOpen);}
        catch{if(!leaveOpen)source.Dispose();throw;}
    }

    private static SparseImageStream Parse(Stream source,long maxOutputBytes,CancellationToken token,bool leaveOpen)
    {
        token.ThrowIfCancellationRequested();
        long sourceLength=source.Length;
        Span<byte> h=stackalloc byte[28];source.ReadExactly(h);
        if(U32(h,0)!=0xed26ff3a||U16(h,4)!=1||U16(h,6)!=0)throw new InvalidDataException("Unsupported sparse version.");
        int fh=U16(h,8),ch=U16(h,10);
        uint block=U32(h,12),blocks=U32(h,16),count=U32(h,20),expected=U32(h,24);
        if(fh<28||ch<12||block==0||block%4!=0||count>10_000_000||fh>sourceLength)
            throw new InvalidDataException("Invalid sparse header.");
        ulong logicalSize=(ulong)block*blocks;
        if(logicalSize>(ulong)maxOutputBytes)throw new InvalidDataException("Sparse logical size exceeds limit.");
        if((ulong)count>(ulong)(sourceLength-fh)/(uint)ch)
            throw new InvalidDataException("Sparse chunk headers exceed source length.");
        source.Position=fh;
        var index=new List<Chunk>(Math.Min((int)count,4096));
        byte[] buffer=ArrayPool<byte>.Shared.Rent(BufferSize);
        Span<byte> header=stackalloc byte[12],word=stackalloc byte[4];
        long written=0;uint crc=uint.MaxValue;
        try
        {
            for(uint i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();
                if(ch>sourceLength-source.Position)throw new InvalidDataException("Truncated sparse chunk header.");
                source.ReadExactly(header);source.Position+=ch-12;
                ushort type=U16(header,0);uint n=U32(header,4),total=U32(header,8);
                ulong bytes=(ulong)n*block;
                if(total<(uint)ch||bytes>logicalSize-(ulong)written||
                   total-(uint)ch>(ulong)(sourceLength-source.Position))
                    throw new InvalidDataException("Invalid sparse chunk size.");
                uint data=total-(uint)ch;
                long start=source.Position;uint pattern=0;
                switch(type)
                {
                    case Raw when data==bytes:break;
                    case Fill when data==4:source.ReadExactly(word);pattern=U32(word,0);break;
                    case Hole when data==0:break;
                    case Crc when n==0&&data==4:
                        source.ReadExactly(word);
                        if(U32(word,0)!=~crc)throw new InvalidDataException("Sparse chunk CRC mismatch.");
                        continue;
                    default:throw new InvalidDataException("Invalid or unsupported sparse chunk.");
                }
                if(bytes!=0)
                {
                    long end=checked(written+(long)bytes);
                    if(index.Count>0&&type!=Raw&&index[^1].Type==type&&index[^1].Pattern==pattern)
                        index[^1]=index[^1] with{End=end};
                    else
                    {
                        if(index.Count>=MaxIndexedChunks)throw new NotSupportedException("Sparse virtual index exceeds one million ranges; expand explicitly first.");
                        index.Add(new(written,end,start,pattern,type));
                    }
                    if(type!=Raw)crc=SparseConverter.UpdateRepeatedWordCrc(crc,pattern,bytes);
                    else
                    {
                        ulong left=bytes;
                        while(left>0)
                        {
                            token.ThrowIfCancellationRequested();
                            int take=(int)Math.Min((ulong)BufferSize,left);
                            source.ReadExactly(buffer.AsSpan(0,take));
                            crc=SparseConverter.UpdateCrc(crc,buffer.AsSpan(0,take));left-=(uint)take;
                        }
                    }
                    written=end;
                }
            }
            if((ulong)written!=logicalSize||source.Position!=sourceLength||source.Length!=sourceLength||
                (expected!=0&&expected!=~crc))
                throw new InvalidDataException("Sparse length, trailing data or checksum mismatch.");
            token.ThrowIfCancellationRequested();
            return new(source,index,written,~crc,leaveOpen,token);
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    private static ushort U16(ReadOnlySpan<byte> b,int offset)=>BinaryPrimitives.ReadUInt16LittleEndian(b[offset..]);
    private static uint U32(ReadOnlySpan<byte> b,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
    private static void WritePattern(Span<byte> dst,uint word,int phase)
    {
        if(word==0){dst.Clear();return;}
        uint rotated=System.Numerics.BitOperations.RotateRight(word,phase*8);
        if(BitConverter.IsLittleEndian)
        {
            int aligned=dst.Length&~3;
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte,uint>(dst[..aligned]).Fill(rotated);
            for(int i=aligned;i<dst.Length;i++)dst[i]=(byte)(rotated>>((i&3)*8));
        }
        else for(int i=0;i<dst.Length;i++)dst[i]=(byte)(rotated>>((i&3)*8));
    }
    private Chunk Find(long at)
    {
        int lo=0,hi=chunks.Count-1;
        while(lo<=hi)
        {
            int mid=lo+(hi-lo)/2;var c=chunks[mid];
            if(at<c.Start)hi=mid-1;else if(at>=c.End)lo=mid+1;else return c;
        }
        throw new InvalidDataException("Sparse index gap.");
    }
    private void Check(){ObjectDisposedException.ThrowIf(disposed,this);}
    public override bool CanRead=>!disposed;
    public override bool CanSeek=>!disposed;
    public override bool CanWrite=>false;
    public override long Length{get{Check();return length;}}
    public override long Position
    {
        get{Check();return position;}
        set{Check();if(value<0)throw new ArgumentOutOfRangeException(nameof(value));position=value;}
    }
    public override long Seek(long offset,SeekOrigin origin)
    {
        Check();
        long target=origin switch{SeekOrigin.Begin=>offset,SeekOrigin.Current=>checked(position+offset),
            SeekOrigin.End=>checked(length+offset),_=>throw new ArgumentOutOfRangeException(nameof(origin))};
        if(target<0)throw new IOException("Negative sparse seek.");
        return position=target;
    }
    public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
    public override int Read(Span<byte> buffer)
    {
        Check();token.ThrowIfCancellationRequested();
        int done=0;
        while(done<buffer.Length&&position<length)
        {
            token.ThrowIfCancellationRequested();var c=Find(position);
            int n=(int)Math.Min(Math.Min(buffer.Length-done,BufferSize),c.End-position);
            var dst=buffer.Slice(done,n);long offset=position-c.Start;
            if(c.Type==Raw){input.Position=checked(c.Source+offset);input.ReadExactly(dst);}
            else WritePattern(dst,c.Pattern,(int)(offset&3));
            position+=n;done+=n;
        }
        return done;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
    {
        Check();token.ThrowIfCancellationRequested();cancellationToken.ThrowIfCancellationRequested();
        int done=0;
        while(done<buffer.Length&&position<length)
        {
            token.ThrowIfCancellationRequested();cancellationToken.ThrowIfCancellationRequested();
            var c=Find(position);
            int n=(int)Math.Min(Math.Min(buffer.Length-done,BufferSize),c.End-position);
            var dst=buffer.Slice(done,n);long offset=position-c.Start;
            if(c.Type==Raw){input.Position=checked(c.Source+offset);await input.ReadExactlyAsync(dst,cancellationToken);}
            else WritePattern(dst.Span,c.Pattern,(int)(offset&3));
            position+=n;done+=n;
        }
        return done;
    }
    public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken)
        =>ReadAsync(buffer.AsMemory(offset,count),cancellationToken).AsTask();
    public override void Flush(){Check();}
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if(!disposed){disposed=true;if(disposing&&!leaveOpen)input.Dispose();}
        base.Dispose(disposing);
    }
}
