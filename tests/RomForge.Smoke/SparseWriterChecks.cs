using System.Buffers.Binary;
using RomForge.Core;

internal static class SparseWriterChecks
{
    private static void Assert(bool condition)
    { if(!condition) throw new Exception("Sparse writer assertion failed."); }
    private static void Reject<T>(Action action) where T:Exception
    {try {action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static void Run()
    {
        byte[] bytes=[0,0,0,0,0,0,0,0,1,2,3,4,5,6,7,8,1,2,3,4];
        // 4-byte blocks are all fills. Larger fixture exercises mixed runs.
        byte[] raw=new byte[4096*5];
        for(int i=8192;i<16384;i++)raw[i]=(byte)(i%251);
        Array.Fill(raw,(byte)0x7f,16384,4096);
        using var encoded=new MemoryStream();
        var result=SparseConverter.Encode(new MemoryStream(raw),encoded);
        Assert(result.ChunkCount==3&&result.RawBytes==raw.Length&&result.SparseBytes==encoded.Length);
        byte[] data=encoded.ToArray();
        Assert(BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28))==0xcac2);
        Assert(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24))==result.Crc32);
        using var expanded=new MemoryStream();
        encoded.Position=0;var decoded=SparseConverter.Expand(encoded,expanded,raw.Length);
        Assert(expanded.ToArray().SequenceEqual(raw)&&decoded.Crc32==result.Crc32);
        using var again=new MemoryStream();SparseConverter.Encode(new MemoryStream(raw),again);
        Assert(again.ToArray().SequenceEqual(data));
        Reject<InvalidDataException>(()=>SparseConverter.Encode(new MemoryStream(new byte[4097]),new MemoryStream()));
        Reject<InvalidDataException>(()=>SparseConverter.Encode(new MemoryStream(),new MemoryStream()));
        Reject<ArgumentOutOfRangeException>(()=>SparseConverter.Encode(new MemoryStream(raw),new MemoryStream(),3));
        Reject<InvalidDataException>(()=>SparseConverter.Encode(new MemoryStream(raw),new MemoryStream(),maxOutputBytes:28));
        Reject<OperationCanceledException>(()=>SparseConverter.Encode(new MemoryStream(raw),new MemoryStream(),token:new CancellationToken(true)));
        using var tiny=new MemoryStream();SparseConverter.Encode(new MemoryStream(bytes),tiny,4);tiny.Position=0;
        using var restored=new MemoryStream();SparseConverter.Expand(tiny,restored,bytes.Length);Assert(restored.ToArray().SequenceEqual(bytes));
        // Independent bitwise CRC reference, including known IEEE test vector and 4-byte tails.
        static uint ReferenceCrc(byte[] source)
        {
            uint crc=uint.MaxValue;
            foreach(byte value in source)
            {
                crc^=value;
                for(int bit=0;bit<8;bit++)crc=(crc&1)!=0?(crc>>1)^0xedb88320u:crc>>1;
            }
            return ~crc;
        }
        Assert(ReferenceCrc("123456789"u8.ToArray())==0xcbf43926u);
        var random=new Random(42);
        foreach(int size in new[]{4,12,4096,65536})
        {
            byte[] sample=new byte[size*3];random.NextBytes(sample);
            Array.Clear(sample,size,size);
            using var packed=new MemoryStream();
            var written=SparseConverter.Encode(new MemoryStream(sample),packed,size);
            Assert(written.Crc32==ReferenceCrc(sample));
            packed.Position=0;using var unpacked=new MemoryStream();
            var read=SparseConverter.Expand(packed,unpacked,sample.Length);
            Assert(read.Crc32==written.Crc32&&unpacked.ToArray().SequenceEqual(sample));
        }
        // Nonzero fill words, long RAW runs and pooled buffers across unusual block sizes.
        foreach(int size in new[]{12,4096,65536,1024*1024})
        {
            byte[] sample=new byte[size*3];random.NextBytes(sample);
            for(int i=size;i<2*size;i+=4)BinaryPrimitives.WriteUInt32LittleEndian(sample.AsSpan(i),0x12345678);
            using var packed=new MemoryStream();
            var written=SparseConverter.Encode(new ShortReadStream(sample),packed,size);
            Assert(written.Crc32==ReferenceCrc(sample));
            packed.Position=0;using var unpacked=new MemoryStream();
            SparseConverter.Expand(packed,unpacked,sample.Length);
            Assert(unpacked.ToArray().SequenceEqual(sample));
        }
        string dir=Path.Combine(Path.GetTempPath(),"romforge-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try
        {
            string src=Path.Combine(dir,"raw.img"),dst=Path.Combine(dir,"sparse.img");
            File.WriteAllBytes(src,raw);SparseConverter.EncodeFile(src,dst);
            Assert(File.ReadAllBytes(dst).SequenceEqual(data)&&File.ReadAllBytes(src).SequenceEqual(raw));
            Reject<IOException>(()=>SparseConverter.EncodeFile(src,dst));
            string bad=Path.Combine(dir,"bad.img");
            Reject<InvalidDataException>(()=>SparseConverter.EncodeFile(src,bad,maxOutputBytes:28));
            Assert(!File.Exists(bad)&&!Directory.EnumerateFiles(dir,"*.partial").Any());
        }
        finally{Directory.Delete(dir,true);}
        Console.WriteLine("24 sparse writer checks passed");
    }
}
