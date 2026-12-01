using System.Buffers.Binary;
using RomForge.Core;

internal static class SparseVirtualChecks
{
    static void Check(bool ok){if(!ok)throw new Exception("Virtual sparse assertion failed.");}
    static void Reject<T>(Action action)where T:Exception{try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    static uint Crc(byte[] bytes)
    {
        uint crc=uint.MaxValue;
        foreach(byte b in bytes){crc^=b;for(int i=0;i<8;i++)crc=(crc&1)!=0?(crc>>1)^0xedb88320u:crc>>1;}
        return ~crc;
    }
    public static async Task Run()
    {
        const int block=4096;
        byte[] raw=new byte[block*5];new Random(73).NextBytes(raw.AsSpan(0,block));
        for(int i=block;i<block*3;i++)raw[i]=(byte)((i&3)+1);
        new Random(91).NextBytes(raw.AsSpan(block*4,block));
        using var file=new MemoryStream();
        using(var w=new BinaryWriter(file,System.Text.Encoding.UTF8,true))
        {
            w.Write(0xed26ff3au);w.Write((ushort)1);w.Write((ushort)0);
            w.Write((ushort)32);w.Write((ushort)16);w.Write((uint)block);w.Write(5u);w.Write(6u);w.Write(Crc(raw));w.Write(0u);
            void Header(ushort type,uint blocks,uint payload){w.Write(type);w.Write((ushort)0);w.Write(blocks);w.Write(payload+16);w.Write(0u);}
            Header(0xcac1,1,block);w.Write(raw,0,block);
            Header(0xcac2,1,4);w.Write(0x04030201u);
            Header(0xcac2,1,4);w.Write(0x04030201u);
            Header(0xcac3,1,0);
            Header(0xcac1,1,block);w.Write(raw,4*block,block);
            Header(0xcac4,0,4);w.Write(Crc(raw));
        }
        byte[] sparse=file.ToArray();
        // Compare mathematical CRC expansion with ordinary full expansion over
        // small/large, zero/nonzero fill runs following a nontrivial RAW prefix.
        foreach(int blocks in new[]{1,2,63,64,65,257,4096})
        {
            foreach(uint pattern in new[]{0u,0x04030201u,0xffffffffu,0x12345678u})
            {
                byte[] sample=new byte[4*(blocks+4)];
                new Random(73).NextBytes(sample.AsSpan(0,16));
                for(int at=16;at<sample.Length;at+=4)BinaryPrimitives.WriteUInt32LittleEndian(sample.AsSpan(at),pattern);
                using var packed=new MemoryStream();
                SparseConverter.Encode(new MemoryStream(sample,false),packed,4);
                packed.Position=0;
                using var virtualSample=SparseImageStream.Open(packed,sample.Length,leaveOpen:true);
                Check(virtualSample.Crc32==Crc(sample));
            }
        }
        // Independent expected value from zlib crc32_combine64 for 8 GiB zeros.
        using(var huge=new MemoryStream())
        {
            using(var w=new BinaryWriter(huge,System.Text.Encoding.UTF8,true))
            {
                w.Write(0xed26ff3au);w.Write((ushort)1);w.Write((ushort)0);
                w.Write((ushort)28);w.Write((ushort)12);w.Write(4096u);w.Write(2097152u);w.Write(1u);w.Write(0x41d912ffu);
                w.Write((ushort)0xcac3);w.Write((ushort)0);w.Write(2097152u);w.Write(12u);
            }
            huge.Position=0;
            using var large=SparseImageStream.Open(huge,8L*1024*1024*1024,leaveOpen:true);
            Check(large.Length==8589934592L&&large.Crc32==0x41d912ffu);
            large.Seek(-7,SeekOrigin.End);var tail=new byte[7];large.ReadExactly(tail);
            Check(tail.All(x=>x==0));
        }
        using var source=new MemoryStream(sparse,false);
        using var view=SparseImageStream.Open(source,raw.Length,leaveOpen:true);
        Check(view.Length==raw.Length&&view.Crc32==Crc(raw)&&view.IndexedChunks==4);
        var random=new Random(7);
        for(int i=0;i<100;i++)
        {
            int offset=random.Next(raw.Length+1),size=random.Next(9000);
            var output=new byte[size];
            view.Position=offset;
            int n=i%2==0?view.Read(output):await view.ReadAsync(output.AsMemory());
            Check(n==Math.Min(size,raw.Length-offset)&&output.AsSpan(0,n).SequenceEqual(raw.AsSpan(offset,n)));
        }
        Check(view.Seek(-3,SeekOrigin.End)==raw.Length-3&&view.ReadByte()==raw[^3]);
        view.Seek(10,SeekOrigin.End);Check(view.ReadByte()==-1);
        Reject<IOException>(()=>view.Seek(-1,SeekOrigin.Begin));
        Reject<NotSupportedException>(()=>view.WriteByte(0));
        Reject<InvalidDataException>(()=>SparseImageStream.Open(new MemoryStream(sparse),raw.Length-1));
        Reject<InvalidDataException>(()=>SparseImageStream.Open(new MemoryStream(sparse.Concat(new byte[]{1}).ToArray()),raw.Length));
        var corrupt=(byte[])sparse.Clone();corrupt[48]^=1;
        Reject<InvalidDataException>(()=>SparseImageStream.Open(new MemoryStream(corrupt),raw.Length));
        corrupt=(byte[])sparse.Clone();corrupt[^1]^=1;
        Reject<InvalidDataException>(()=>SparseImageStream.Open(new MemoryStream(corrupt),raw.Length));
        Reject<InvalidDataException>(()=>SparseImageStream.Open(new MemoryStream(sparse[..^1]),raw.Length));
        Reject<OperationCanceledException>(()=>SparseImageStream.Open(new MemoryStream(sparse),raw.Length,new CancellationToken(true)));
        view.Dispose();Check(source.CanRead);
        Reject<ObjectDisposedException>(()=>view.ReadByte());
        Console.WriteLine("Virtual sparse: 100 random sync/async reads, CRC, mixed chunks, extended headers, seek, bounds, cancellation and ownership verified.");
    }
}
