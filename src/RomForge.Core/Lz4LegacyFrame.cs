using System.Buffers;
using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>Legacy LZ4 framing (independent 8 MiB blocks, implicit EOF).
/// Encoder uses bounded independent greedy match compression.</summary>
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
        token.ThrowIfCancellationRequested();
        using var output=new MemoryStream();int pos=4;int blocks=0;
        byte[] scratch=ArrayPool<byte>.Shared.Rent(Math.Max(1,Math.Min(Block,maxDecodedBytes)));
        try
        {
        while(pos<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            if(bytes.Length-pos<4)throw new InvalidDataException("Truncated LZ4 block header.");
            uint size=BinaryPrimitives.ReadUInt32LittleEndian(bytes[pos..]);pos+=4;
            if(size==0||size>MaxEncodedBlock||size>(uint)(bytes.Length-pos))
                throw new InvalidDataException("Invalid legacy LZ4 block size.");
            int limit=(int)Math.Min(Block,maxDecodedBytes-output.Length);
            int decoded=Lz4BlockDecoder.DecodeInto(bytes.Slice(pos,(int)size),scratch.AsSpan(0,limit),token);
            pos+=(int)size;
            if(decoded==0||(pos<bytes.Length&&decoded!=Block))
                throw new InvalidDataException("Invalid legacy LZ4 block length.");
            output.Write(scratch,0,decoded);blocks++;
        }
        if(blocks==0)throw new InvalidDataException("Empty legacy LZ4 frame.");
        return output.ToArray();
        }
        finally{ArrayPool<byte>.Shared.Return(scratch);}
    }
    public static void Encode(ReadOnlySpan<byte> bytes,Stream output,CancellationToken token=default)
    {
        if(bytes.Length==0||bytes.Length>RamdiskEngine.Maximum||!output.CanWrite)
            throw new InvalidDataException("Invalid legacy LZ4 input.");
        token.ThrowIfCancellationRequested();
        Span<byte> number=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(number,Magic);output.Write(number);
        int pos=0;
        while(pos<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int n=Math.Min(Block,bytes.Length-pos);
            byte[] encoded=Lz4BlockEncoder.Encode(bytes.Slice(pos,n),token);
            BinaryPrimitives.WriteUInt32LittleEndian(number,(uint)encoded.Length);output.Write(number);
            output.Write(encoded);pos+=n;
        }
    }
}
