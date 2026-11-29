using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>Legacy LZ4 framing (independent 8 MiB blocks, implicit EOF).
/// Encoder emits valid literal-only blocks, prioritizing correctness over compression ratio.</summary>
public static class Lz4LegacyFrame
{
    private const uint Magic=0x184c2102;
    private const int Block=8*1024*1024;
    private const int MaxEncodedBlock=Block+Block/255+16;
    public static bool IsLegacy(ReadOnlySpan<byte> bytes)=>bytes.Length>=4&&BinaryPrimitives.ReadUInt32LittleEndian(bytes)==Magic;
    public static byte[] Decode(ReadOnlySpan<byte> bytes,int maxDecodedBytes,CancellationToken token=default)
    {
        if(!IsLegacy(bytes)||maxDecodedBytes<0||maxDecodedBytes>RamdiskEngine.Maximum)
            throw new InvalidDataException("Invalid legacy LZ4 frame or output limit.");
        using var output=new MemoryStream();int pos=4;int blocks=0;
        while(pos<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            if(bytes.Length-pos<4)throw new InvalidDataException("Truncated LZ4 block header.");
            uint size=BinaryPrimitives.ReadUInt32LittleEndian(bytes[pos..]);pos+=4;
            if(size==0||size>MaxEncodedBlock||size>(uint)(bytes.Length-pos))
                throw new InvalidDataException("Invalid legacy LZ4 block size.");
            int limit=(int)Math.Min(Block,maxDecodedBytes-output.Length);
            byte[] decoded=Lz4BlockDecoder.DecodeBounded(bytes.Slice(pos,(int)size),limit);
            pos+=(int)size;
            if(decoded.Length==0||(pos<bytes.Length&&decoded.Length!=Block))
                throw new InvalidDataException("Invalid legacy LZ4 block length.");
            output.Write(decoded);blocks++;
        }
        if(blocks==0)throw new InvalidDataException("Empty legacy LZ4 frame.");
        return output.ToArray();
    }
    public static void Encode(ReadOnlySpan<byte> bytes,Stream output,CancellationToken token=default)
    {
        if(bytes.Length==0||bytes.Length>RamdiskEngine.Maximum||!output.CanWrite)
            throw new InvalidDataException("Invalid legacy LZ4 input.");
        Span<byte> number=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(number,Magic);output.Write(number);
        int pos=0;
        while(pos<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int n=Math.Min(Block,bytes.Length-pos);
            int extra=n>=15?(n-15)/255+1:0;
            BinaryPrimitives.WriteUInt32LittleEndian(number,(uint)(1+extra+n));output.Write(number);
            output.WriteByte((byte)(Math.Min(n,15)<<4));
            if(n>=15)
            {
                int rest=n-15;
                while(rest>=255){output.WriteByte(255);rest-=255;}
                output.WriteByte((byte)rest);
            }
            output.Write(bytes.Slice(pos,n));pos+=n;
        }
    }
}
