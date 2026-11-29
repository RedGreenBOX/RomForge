using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>Independent raw LZ4 block decoder, without dictionary or frame support.
/// Input must be exactly one block, output length supplied by the container.</summary>
public static class Lz4BlockDecoder
{
    public static byte[] Decode(ReadOnlySpan<byte> input,int decodedBytes,int maxDecodedBytes=16*1024*1024)
    {
        if(decodedBytes<0||maxDecodedBytes<0||decodedBytes>maxDecodedBytes)
            throw new InvalidDataException("LZ4 output limit exceeded.");
        byte[] result=DecodeBounded(input,decodedBytes);
        if(result.Length!=decodedBytes)throw new InvalidDataException("LZ4 decoded length mismatch.");
        return result;
    }
    public static byte[] DecodeBounded(ReadOnlySpan<byte> input,int maxDecodedBytes)
    {
        if(maxDecodedBytes<0||maxDecodedBytes>16*1024*1024)throw new InvalidDataException("Invalid LZ4 output bound.");
        var output=new byte[maxDecodedBytes];
        int i=0,o=0;
        while(i<input.Length)
        {
            byte token=input[i++];
            int literals=Length(input,ref i,token>>4,output.Length-o);
            if(literals>input.Length-i)throw new InvalidDataException("Truncated LZ4 literals.");
            input.Slice(i,literals).CopyTo(output.AsSpan(o));i+=literals;o+=literals;
            if(i==input.Length)
            {
                return o==output.Length?output:output.AsSpan(0,o).ToArray();
            }
            if(input.Length-i<2)throw new InvalidDataException("Truncated LZ4 offset.");
            int distance=BinaryPrimitives.ReadUInt16LittleEndian(input[i..]);i+=2;
            if(distance==0||distance>o||output.Length-o<4)throw new InvalidDataException("Invalid LZ4 match.");
            int length=4+Length(input,ref i,token&15,output.Length-o-4);
            // Bytewise overlapping match is required by LZ4.
            for(int j=0;j<length;j++)output[o+j]=output[o-distance+j];
            o+=length;
        }
        throw new InvalidDataException("Missing terminal literal sequence.");
    }
    private static int Length(ReadOnlySpan<byte> input,ref int i,int initial,int limit)
    {
        int length=initial;
        if(length>limit)throw new InvalidDataException("LZ4 length exceeds output.");
        if(initial==15)
        {
            byte b;
            do
            {
                if(i>=input.Length)throw new InvalidDataException("Truncated LZ4 length.");
                b=input[i++];
                if(b>limit-length)throw new InvalidDataException("LZ4 length exceeds output.");
                length+=b;
            }while(b==255);
        }
        return length;
    }
}
