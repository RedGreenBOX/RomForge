using System.Buffers;
using System.Security.Cryptography;

namespace RomForge.Core;

// Shared bounded primitives. Callers own streams, scratch and transaction policy.
internal static class BinaryImageIO
{
    internal const int TransferBufferSize=1024*1024;
    internal static void ReadAt(Stream input,ulong offset,Span<byte> destination,ulong limit,string error)
    {
        if(offset>limit||(ulong)destination.Length>limit-offset||offset>long.MaxValue)
            throw new InvalidDataException(error);
        input.Position=(long)offset;
        input.ReadExactly(destination);
    }

    internal static async Task<bool> EqualRangesAsync(Stream first,long firstOffset,Stream second,long secondOffset,
        long bytes,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!first.CanRead||!first.CanSeek||!second.CanRead||!second.CanSeek||
            bytes<0||firstOffset<0||secondOffset<0||firstOffset>first.Length||secondOffset>second.Length||
            bytes>first.Length-firstOffset||bytes>second.Length-secondOffset)
            throw new InvalidDataException("Comparison range outside image.");
        if(bytes==0)return true;
        int capacity=(int)Math.Min(64*1024,bytes);
        byte[] a=ArrayPool<byte>.Shared.Rent(capacity);
        byte[]? b=null;
        try
        {
            b=ArrayPool<byte>.Shared.Rent(capacity);
            long pos=0;
            while(pos<bytes)
            {
                token.ThrowIfCancellationRequested();
                int n=(int)Math.Min(capacity,bytes-pos);
                first.Position=firstOffset+pos;
                await first.ReadExactlyAsync(a.AsMemory(0,n),token).ConfigureAwait(false);
                second.Position=secondOffset+pos;
                await second.ReadExactlyAsync(b.AsMemory(0,n),token).ConfigureAwait(false);
                if(!a.AsSpan(0,n).SequenceEqual(b.AsSpan(0,n)))return false;
                pos+=n;
            }
            token.ThrowIfCancellationRequested();return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(a);
            if(b!=null)ArrayPool<byte>.Shared.Return(b);
        }
    }

    private static void ValidateTransfer(Stream input,Stream output,ulong bytes,int capacity,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!input.CanRead||!output.CanWrite||ReferenceEquals(input,output)||(capacity==0&&bytes!=0))
            throw new ArgumentException("Separate readable and writable streams and nonempty scratch required.");
    }

    internal static void CopyExactly(Stream input,Stream output,ulong bytes,Span<byte> scratch,
        CancellationToken token,IncrementalHash? hash=null)
    {
        ValidateTransfer(input,output,bytes,scratch.Length,token);
        while(bytes!=0)
        {
            token.ThrowIfCancellationRequested();
            int count=(int)Math.Min(bytes,(ulong)scratch.Length);
            var chunk=scratch[..count];
            input.ReadExactly(chunk);
            hash?.AppendData(chunk);
            output.Write(chunk);
            bytes-=(uint)count;
        }
        token.ThrowIfCancellationRequested();
    }

    internal static async Task CopyExactlyAsync(Stream input,Stream output,ulong bytes,Memory<byte> scratch,
        CancellationToken token,IncrementalHash? hash=null)
    {
        ValidateTransfer(input,output,bytes,scratch.Length,token);
        while(bytes!=0)
        {
            token.ThrowIfCancellationRequested();
            int count=(int)Math.Min(bytes,(ulong)scratch.Length);
            var chunk=scratch[..count];
            await input.ReadExactlyAsync(chunk,token).ConfigureAwait(false);
            hash?.AppendData(chunk.Span);
            await output.WriteAsync(chunk,token).ConfigureAwait(false);
            bytes-=(uint)count;
        }
        token.ThrowIfCancellationRequested();
    }

    internal static async Task WriteZerosAsync(Stream output,ulong bytes,Memory<byte> scratch,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!output.CanWrite||(scratch.IsEmpty&&bytes!=0))throw new ArgumentException("Writable stream and nonempty scratch required.");
        scratch.Span.Clear();
        while(bytes!=0)
        {
            token.ThrowIfCancellationRequested();
            int count=(int)Math.Min(bytes,(ulong)scratch.Length);
            await output.WriteAsync(scratch[..count],token).ConfigureAwait(false);
            bytes-=(uint)count;
        }
        token.ThrowIfCancellationRequested();
    }
}
