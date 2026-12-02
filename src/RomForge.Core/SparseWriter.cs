using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
namespace RomForge.Core;

public sealed record SparseWriteResult(long RawBytes,long SparseBytes,uint Crc32,uint ChunkCount);

public static partial class SparseConverter
{
    // Emits RAW and FILL chunks. Zero blocks use FILL (not DONT_CARE) to preserve
    // zero-write semantics when the output is later consumed by a flasher.
    // Stream output must be empty and seekable; discard it on failure.
    public static SparseWriteResult Encode(Stream input,Stream output,int blockSize=4096,
        long maxOutputBytes=long.MaxValue,CancellationToken token=default)
    {
        if(ReferenceEquals(input,output)||!input.CanRead||!input.CanSeek||!output.CanWrite||!output.CanSeek||
            input.Position!=0||output.Position!=0||output.Length!=0)
            throw new ArgumentException("Separate seekable streams at position zero and empty output required.");
        if(blockSize<4||blockSize>1024*1024||blockSize%4!=0)
            throw new ArgumentOutOfRangeException(nameof(blockSize));
        long length=input.Length;
        if(length<=0||length%blockSize!=0||length/blockSize>uint.MaxValue)
            throw new InvalidDataException("RAW length must be a positive whole number of blocks within format limits.");
        if(maxOutputBytes<28) throw new InvalidDataException("Sparse output limit exceeded.");
        token.ThrowIfCancellationRequested();
        uint totalBlocks=(uint)(length/blockSize);
        int runCapacity=(int)Math.Min(length,Math.Max(blockSize,(1024*1024/blockSize)*blockSize));
        byte[] block=ArrayPool<byte>.Shared.Rent(blockSize);
        byte[]? rentedRun=null;
        try
        {
        byte[] run=rentedRun=ArrayPool<byte>.Shared.Rent(runCapacity);
        using var writer=new BinaryWriter(output,System.Text.Encoding.UTF8,true);
        writer.Write(0xed26ff3au);writer.Write((ushort)1);writer.Write((ushort)0);
        writer.Write((ushort)28);writer.Write((ushort)12);writer.Write((uint)blockSize);
        writer.Write(totalBlocks);writer.Write(0u);writer.Write(0u);
        uint crc=uint.MaxValue,chunks=0,runBlocks=0,fillWord=0;
        bool fill=false;
        void FlushRun()
        {
            if(runBlocks==0) return;
            token.ThrowIfCancellationRequested();
            uint dataBytes=fill?4u:checked(runBlocks*(uint)blockSize);
            uint chunkBytes=checked(12u+dataBytes);
            if(chunks>=9_999_999||chunkBytes>maxOutputBytes-output.Position)
                throw new InvalidDataException("Sparse chunk or output limit exceeded.");
            writer.Write(fill?(ushort)0xcac2:(ushort)0xcac1);
            writer.Write((ushort)0);writer.Write(runBlocks);writer.Write(chunkBytes);
            if(fill)
            {
                writer.Write(fillWord);
                crc=UpdateRepeatedWordCrc(crc,fillWord,(ulong)runBlocks*(uint)blockSize);
            }
            else
            {
                crc=UpdateCrc(crc,run.AsSpan(0,(int)dataBytes));
                writer.Write(run,0,(int)dataBytes);
            }
            chunks++;runBlocks=0;
        }
        for(uint i=0;i<totalBlocks;i++)
        {
            token.ThrowIfCancellationRequested();
            var data=block.AsSpan(0,blockSize);
            input.ReadExactly(data);
            uint word=BinaryPrimitives.ReadUInt32LittleEndian(data);
            // Compare native words for equality only; serialized fill is always little-endian.
            var words=MemoryMarshal.Cast<byte,uint>(data);
            bool isFill=!words[1..].ContainsAnyExcept(words[0]);
            if(runBlocks!=0&&(isFill!=fill||(isFill&&word!=fillWord)||
                (!isFill&&runBlocks>=(uint)(runCapacity/blockSize)))) FlushRun();
            if(runBlocks==0){fill=isFill;fillWord=word;}
            if(!fill) data.CopyTo(run.AsSpan(checked((int)runBlocks*blockSize),blockSize));
            runBlocks++;
        }
        FlushRun();
        if(input.ReadByte()!=-1||input.Length!=length) throw new InvalidDataException("RAW input changed during encoding.");
        token.ThrowIfCancellationRequested();
        long end=output.Position;
        output.Position=20;writer.Write(chunks);writer.Write(~crc);writer.Flush();
        output.Position=end;
        return new(length,end,~crc,chunks);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
            if(rentedRun!=null)ArrayPool<byte>.Shared.Return(rentedRun);
        }
    }

    public static SparseWriteResult EncodeFile(string source,string destination,int blockSize=4096,
        long maxOutputBytes=long.MaxValue,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();ImageWorkspace.Ordinary(source);
        destination=PipelinePaths.NewDirectory(destination);
        string temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            SparseWriteResult result;
            using(var input=File.OpenRead(source))
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {created=true;result=Encode(input,output,blockSize,maxOutputBytes,token);output.Flush(true);}
            token.ThrowIfCancellationRequested();
            File.Move(temporary,destination,false);created=false;
            return result;
        }
        finally {if(created) File.Delete(temporary);}
    }
}
