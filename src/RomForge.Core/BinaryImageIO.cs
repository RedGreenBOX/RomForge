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
