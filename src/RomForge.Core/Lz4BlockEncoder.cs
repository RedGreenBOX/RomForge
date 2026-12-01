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
        try
        {
        positions.AsSpan(0,65536).Fill(-1);
        using var output=new MemoryStream();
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
            Emit(output,input.Slice(anchor,literal),pos-prior,match);
            int end=pos+match;
            // Fill only a few recent positions; avoid rescanning long matches.
            for(int p=Math.Max(pos+1,end-3);p<end&&p<=input.Length-4;p++)
                positions[Hash(input[p..])]=p;
            anchor=pos=end;
        }
        token.ThrowIfCancellationRequested();
        Emit(output,input[anchor..],0,0);
        // A literal-only block is always a valid fallback for incompressible data.
        int literalSize=1+input.Length+(input.Length>=15?(input.Length-15)/255+1:0);
        if(output.Length>literalSize)
        {
            output.SetLength(0);output.Position=0;
            Emit(output,input,0,0);
        }
        return output.ToArray();
        }
        finally{ArrayPool<int>.Shared.Return(positions);}
    }
    private static int Hash(ReadOnlySpan<byte> b)=>(int)(unchecked(BinaryPrimitives.ReadUInt32LittleEndian(b)*2654435761u)>>16);
    private static void Emit(Stream output,ReadOnlySpan<byte> literal,int distance,int match)
    {
        int m=distance==0?0:match-4;
        output.WriteByte((byte)((Math.Min(literal.Length,15)<<4)|Math.Min(m,15)));
        if(literal.Length>=15)Length(output,literal.Length-15);
        output.Write(literal);
        if(distance==0)return;
        Span<byte> offset=stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(offset,(ushort)distance);output.Write(offset);
        if(m>=15)Length(output,m-15);
    }
    private static void Length(Stream output,int n)
    {
        if(n<255){output.WriteByte((byte)n);return;}
        Span<byte> repeat=stackalloc byte[128];repeat.Fill(255);
        int full=n/255;
        while(full>0)
        {
            int count=Math.Min(repeat.Length,full);
            output.Write(repeat[..count]);full-=count;
        }
        output.WriteByte((byte)(n%255));
    }
}
