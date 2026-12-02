using System.Buffers;
using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>Independent greedy LZ4 block encoder, bounded 8 MiB input.</summary>
public static class Lz4BlockEncoder
{
    public static byte[] Encode(ReadOnlySpan<byte> input,CancellationToken token=default)
    {
        if(input.Length>8*1024*1024)throw new InvalidDataException("LZ4 input exceeds block limit.");
        token.ThrowIfCancellationRequested();
        int[] positions=ArrayPool<int>.Shared.Rent(65536);
        byte[]? rented=null;
        try
        {
        positions.AsSpan(0,65536).Fill(-1);
        int literalSize=1+input.Length+(input.Length>=15?(input.Length-15)/255+1:0);
        rented=ArrayPool<byte>.Shared.Rent(literalSize);
        Span<byte> output=rented.AsSpan(0,literalSize);
        int written=0;
        int anchor=0,pos=0,nextCancellationCheck=0;
        while(pos<=input.Length-12)
        {
            if(pos>=nextCancellationCheck)
            {token.ThrowIfCancellationRequested();nextCancellationCheck=pos+4096;}
            int h=Hash(input[pos..]);int prior=positions[h];positions[h]=pos;
            if(prior<0||pos-prior>65535||!input.Slice(prior,4).SequenceEqual(input.Slice(pos,4)))
            {pos++;continue;}
            int match=4,limit=input.Length-5-pos;
            while(match<limit)
            {
                token.ThrowIfCancellationRequested();
                int count=Math.Min(4096,limit-match);
                int same=input.Slice(prior+match,count).CommonPrefixLength(input.Slice(pos+match,count));
                match+=same;
                if(same!=count)break;
            }
            int literal=pos-anchor;
            if(!Emit(output,ref written,input.Slice(anchor,literal),pos-prior,match))
                return LiteralOnly(input,output);
            int end=pos+match;
            // Fill only a few recent positions; avoid rescanning long matches.
            for(int p=Math.Max(pos+1,end-3);p<end&&p<=input.Length-4;p++)
                positions[Hash(input[p..])]=p;
            anchor=pos=end;
        }
        token.ThrowIfCancellationRequested();
        if(!Emit(output,ref written,input[anchor..],0,0))return LiteralOnly(input,output);
        return output[..written].ToArray();
        }
        finally
        {
            if(rented!=null)ArrayPool<byte>.Shared.Return(rented);
            ArrayPool<int>.Shared.Return(positions);
        }
    }
    private static int Hash(ReadOnlySpan<byte> b)=>(int)(unchecked(BinaryPrimitives.ReadUInt32LittleEndian(b)*2654435761u)>>16);
    private static byte[] LiteralOnly(ReadOnlySpan<byte> input,Span<byte> output)
    {
        int written=0;
        if(!Emit(output,ref written,input,0,0))throw new InvalidOperationException("Literal output bound miscalculated.");
        return output[..written].ToArray();
    }
    private static int ExtraLength(int n)=>n>=15?(n-15)/255+1:0;
    private static bool Emit(Span<byte> output,ref int pos,ReadOnlySpan<byte> literal,int distance,int match)
    {
        int m=distance==0?0:match-4;
        int required=1+ExtraLength(literal.Length)+literal.Length+(distance==0?0:2+ExtraLength(m));
        if(required>output.Length-pos)return false;
        output[pos++]=(byte)((Math.Min(literal.Length,15)<<4)|Math.Min(m,15));
        if(literal.Length>=15)Length(output,ref pos,literal.Length-15);
        literal.CopyTo(output[pos..]);pos+=literal.Length;
        if(distance==0)return true;
        BinaryPrimitives.WriteUInt16LittleEndian(output[pos..],(ushort)distance);pos+=2;
        if(m>=15)Length(output,ref pos,m-15);
        return true;
    }
    private static void Length(Span<byte> output,ref int pos,int n)
    {
        int full=n/255;
        output.Slice(pos,full).Fill(255);pos+=full;
        output[pos++]=(byte)(n%255);
    }
}
