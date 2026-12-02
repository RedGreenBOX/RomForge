using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>Independent raw LZ4 block decoder, without dictionary or frame support.
/// Input must be exactly one block, output length supplied by the container.</summary>
public static class Lz4BlockDecoder
{
    public static byte[] Decode(ReadOnlySpan<byte> input,int decodedBytes,int maxDecodedBytes=16*1024*1024,CancellationToken token=default)
    {
        if(decodedBytes<0||maxDecodedBytes<0||decodedBytes>maxDecodedBytes)
            throw new InvalidDataException("LZ4 output limit exceeded.");
        if(decodedBytes>16*1024*1024)throw new InvalidDataException("Invalid LZ4 output bound.");
        token.ThrowIfCancellationRequested();
        byte[] result=new byte[decodedBytes];
        if(DecodeInto(input,result,token)!=decodedBytes)throw new InvalidDataException("LZ4 decoded length mismatch.");
        return result;
    }
    public static byte[] DecodeBounded(ReadOnlySpan<byte> input,int maxDecodedBytes,CancellationToken token=default)
    {
        if(maxDecodedBytes<0||maxDecodedBytes>16*1024*1024)throw new InvalidDataException("Invalid LZ4 output bound.");
        token.ThrowIfCancellationRequested();
        var output=new byte[maxDecodedBytes];
        int actual=DecodeInto(input,output,token);
        return actual==output.Length?output:output.AsSpan(0,actual).ToArray();
    }
    internal static int DecodeInto(ReadOnlySpan<byte> input,Span<byte> output,CancellationToken token=default)
    {
        if(output.Length>16*1024*1024)throw new InvalidDataException("Invalid LZ4 output bound.");
        token.ThrowIfCancellationRequested();
        int i=0,o=0;
        while(i<input.Length)
        {
            token.ThrowIfCancellationRequested();
            byte marker=input[i++];
            int literals=Length(input,ref i,marker>>4,output.Length-o,token);
            if(literals>input.Length-i)throw new InvalidDataException("Truncated LZ4 literals.");
            input.Slice(i,literals).CopyTo(output[o..]);i+=literals;o+=literals;
            if(i==input.Length)
            {
                return o;
            }
            if(input.Length-i<2)throw new InvalidDataException("Truncated LZ4 offset.");
            int distance=BinaryPrimitives.ReadUInt16LittleEndian(input[i..]);i+=2;
            if(distance==0||distance>o||output.Length-o<4)throw new InvalidDataException("Invalid LZ4 match.");
            int length=4+Length(input,ref i,marker&15,output.Length-o-4,token);
            // Seed with already decoded bytes, then double the available repeating prefix.
            // CopyTo has memmove semantics; each source region is fully initialized.
            if(distance==1)output.Slice(o,length).Fill(output[o-1]);
            else
            {
                int copied=Math.Min(distance,length);
                output.Slice(o-distance,copied).CopyTo(output[o..]);
                while(copied<length)
                {
                    token.ThrowIfCancellationRequested();
                    int take=Math.Min(copied,length-copied);
                    output.Slice(o,take).CopyTo(output[(o+copied)..]);
                    copied+=take;
                }
            }
            o+=length;
        }
        throw new InvalidDataException("Missing terminal literal sequence.");
    }
    private static int Length(ReadOnlySpan<byte> input,ref int i,int initial,int limit,CancellationToken token)
    {
        int length=initial;
        if(length>limit)throw new InvalidDataException("LZ4 length exceeds output.");
        if(initial==15)
        {
            byte b;
            do
            {
                if(i>=input.Length)throw new InvalidDataException("Truncated LZ4 length.");
                if((i&4095)==0)token.ThrowIfCancellationRequested();
                b=input[i++];
                if(b>limit-length)throw new InvalidDataException("LZ4 length exceeds output.");
                length+=b;
            }while(b==255);
        }
        return length;
    }
}
