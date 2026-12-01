using System.Buffers;
using System.Buffers.Binary;
namespace RomForge.Core;

public sealed record SparseResult(long BytesWritten, uint Crc32, uint ChunkCount);
public static partial class SparseConverter
{
    private static readonly uint[] Table = Enumerable.Range(0,256).Select(i => {
        uint c=(uint)i; for(int j=0;j<8;j++) c=(c&1)!=0 ? 0xedb88320u^(c>>1) : c>>1; return c;
    }).ToArray();

    private static readonly uint[][] Slices=CreateSlices();
    private static uint[][] CreateSlices()
    {
        var slices=new uint[8][];
        slices[0]=Table;
        for(int i=1;i<slices.Length;i++)
        {
            slices[i]=new uint[256];
            for(int j=0;j<256;j++)
            {
                uint value=slices[i-1][j];
                slices[i][j]=(value>>8)^Table[value&255];
            }
        }
        return slices;
    }
    internal static uint UpdateCrc(uint crc,ReadOnlySpan<byte> data)
    {
        if(System.Runtime.Intrinsics.Arm.Crc32.Arm64.IsSupported)
        {
            while(data.Length>=8)
            {
                crc=System.Runtime.Intrinsics.Arm.Crc32.Arm64.ComputeCrc32(crc,BinaryPrimitives.ReadUInt64LittleEndian(data));data=data[8..];
            }
            foreach(byte b in data)crc=System.Runtime.Intrinsics.Arm.Crc32.ComputeCrc32(crc,b);
            return crc;
        }
        var t=Slices;
        while(data.Length>=8)
        {
            uint a=BinaryPrimitives.ReadUInt32LittleEndian(data)^crc;
            uint b=BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc=t[7][a&255]^t[6][(a>>8)&255]^t[5][(a>>16)&255]^t[4][a>>24]
                ^t[3][b&255]^t[2][(b>>8)&255]^t[1][(b>>16)&255]^t[0][b>>24];
            data=data[8..];
        }
        foreach(byte value in data)crc=Table[(crc^value)&255]^(crc>>8);
        return crc;
    }

    // Each fixed four-byte word transforms the uncomplemented CRC state by
    // an affine map. Precompute powers of the zero-word linear map and
    // exponentiate the word-dependent constant; O(log words), no virtual bytes.
    private static readonly uint[][] WordPowers=CreateWordPowers();
    private static uint ApplyMatrix(uint[] matrix,uint state)
    {
        uint result=0;
        while(state!=0)
        {
            int bit=System.Numerics.BitOperations.TrailingZeroCount(state);
            result^=matrix[bit];state&=state-1;
        }
        return result;
    }
    private static uint[][] CreateWordPowers()
    {
        var powers=new uint[62][];
        Span<byte> zero=stackalloc byte[4];zero.Clear();
        powers[0]=new uint[32];
        for(int i=0;i<32;i++)powers[0][i]=UpdateCrc(1u<<i,zero);
        for(int i=1;i<powers.Length;i++)
        {
            var previous=powers[i-1];
            var next=powers[i]=new uint[32];
            for(int j=0;j<32;j++)next[j]=ApplyMatrix(previous,previous[j]);
        }
        return powers;
    }
    internal static uint UpdateRepeatedWordCrc(uint crc,uint word,ulong bytes)
    {
        if((bytes&3)!=0)throw new ArgumentException("Word-aligned CRC length required.");
        if(bytes==0)return crc;
        if(bytes<=256)
        {
            Span<byte> small=stackalloc byte[256];
            for(int i=0;i<(int)bytes;i+=4)BinaryPrimitives.WriteUInt32LittleEndian(small[i..],word);
            return UpdateCrc(crc,small[..(int)bytes]);
        }
        Span<byte> data=stackalloc byte[4];BinaryPrimitives.WriteUInt32LittleEndian(data,word);
        uint constant=UpdateCrc(0,data);
        ulong words=bytes/4;int level=0;
        while(words!=0)
        {
            var matrix=WordPowers[level++];
            if((words&1)!=0)crc=ApplyMatrix(matrix,crc)^constant;
            words>>=1;
            if(words!=0)constant=ApplyMatrix(matrix,constant)^constant;
        }
        return crc;
    }

    // Output must be a new empty staging stream. Callers must discard it on any error.
    public static SparseResult Expand(Stream input, Stream output, long maxOutputBytes, CancellationToken token=default)
    {
        if (ReferenceEquals(input,output) || !input.CanRead || !output.CanWrite || maxOutputBytes<0)
            throw new ArgumentException("Invalid streams or limit.");
        if (output.CanSeek && (output.Position!=0 || output.Length!=0)) throw new ArgumentException("Output must be empty.");
        token.ThrowIfCancellationRequested();
        var h=new byte[28]; input.ReadExactly(h);
        if (U32(h,0)!=0xed26ff3a || U16(h,4)!=1 || U16(h,6)!=0) throw new InvalidDataException("Unsupported sparse version.");
        int fh=U16(h,8), ch=U16(h,10); uint block=U32(h,12), blocks=U32(h,16), chunks=U32(h,20), expectedCrc=U32(h,24);
        if(fh<28 || ch<12 || block==0 || block%4!=0 || chunks>10_000_000)
            throw new InvalidDataException("Invalid sparse header.");
        ulong size=(ulong)block*blocks;
        if(size>(ulong)maxOutputBytes) throw new InvalidDataException("Output limit exceeded.");
        if(input.CanSeek&&(fh-28>input.Length-input.Position||
            (ulong)chunks>(ulong)(input.Length-input.Position-(fh-28))/(uint)ch))
            throw new InvalidDataException("Sparse chunk headers exceed source length.");
        input.ReadExactly(new byte[fh-28]);
        var header=new byte[ch]; var word=new byte[4];
        const int bufferSize=BinaryImageIO.TransferBufferSize;
        byte[] buffer=ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
        uint crc=uint.MaxValue; ulong written=0;
        for(uint i=0;i<chunks;i++)
        {
            token.ThrowIfCancellationRequested(); input.ReadExactly(header);
            int type=U16(header,0); uint n=U32(header,4), total=U32(header,8);
            ulong bytes=(ulong)n*block;
            if(total<(uint)ch || bytes>size-written) throw new InvalidDataException("Invalid sparse chunk size.");
            ulong data=total-(uint)ch;
            if(input.CanSeek&&data>(ulong)(input.Length-input.Position))throw new InvalidDataException("Truncated sparse chunk data.");
            uint pattern=0;
            switch(type)
            {
                case 0xcac1 when data==bytes: break;
                case 0xcac2 when data==4:
                    input.ReadExactly(word);
                    int fillBytes=(int)Math.Min((ulong)bufferSize,bytes);
                    uint fill=BitConverter.ToUInt32(word);pattern=U32(word,0);
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte,uint>(buffer.AsSpan(0,fillBytes)).Fill(fill);
                    break;
                case 0xcac3 when data==0: buffer.AsSpan(0,(int)Math.Min((ulong)bufferSize,bytes)).Clear(); break;
                case 0xcac4 when n==0 && data==4:
                    input.ReadExactly(word);
                    if(U32(word,0)!=~crc) throw new InvalidDataException("Sparse chunk CRC mismatch.");
                    continue;
                default: throw new InvalidDataException("Invalid or unsupported sparse chunk.");
            }
            if(type!=0xcac1)crc=UpdateRepeatedWordCrc(crc,pattern,bytes);
            ulong remaining=bytes;
            while(remaining>0)
            {
                token.ThrowIfCancellationRequested();
                int take=(int)Math.Min((ulong)bufferSize,remaining);
                if(type==0xcac1) input.ReadExactly(buffer.AsSpan(0,take));
                output.Write(buffer,0,take);
                if(type==0xcac1)crc=UpdateCrc(crc,buffer.AsSpan(0,take));
                remaining-=(uint)take; written+=(uint)take;
            }
        }
        if(written!=size || input.ReadByte()!=-1 || (expectedCrc!=0 && expectedCrc!=~crc))
            throw new InvalidDataException("Sparse length, trailing data or checksum mismatch.");
        token.ThrowIfCancellationRequested();
        return new SparseResult((long)written,~crc,chunks);
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    public static SparseResult ExpandFile(string source,string destination,long maxOutputBytes,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();ImageWorkspace.Ordinary(source);
        destination=Path.GetFullPath(destination);
        if(File.Exists(destination)) throw new IOException("Destination already exists.");
        string temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try {
            SparseResult result;
            using(var input=File.OpenRead(source))
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { created=true; result=Expand(input,output,maxOutputBytes,token); output.Flush(true); }
            token.ThrowIfCancellationRequested(); File.Move(temporary,destination,false); created=false; return result;
        } finally { if(created) File.Delete(temporary); }
    }
    private static ushort U16(byte[] a,int i)=>BinaryPrimitives.ReadUInt16LittleEndian(a.AsSpan(i));
    private static uint U32(byte[] a,int i)=>BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(i));
}
