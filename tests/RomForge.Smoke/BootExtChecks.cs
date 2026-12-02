using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;
internal static class BootExtChecks
{
    static void U16(byte[] b,int o,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o),v);
    static void U32(byte[] b,int o,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o),v);
    static void BE(byte[] b,int o,uint v)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o),v);
    static void Assert(bool ok){if(!ok)throw new Exception("Boot/EXT assertion failed.");}
    static void Reject<T>(Action action) where T:Exception
    {try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static void Run()
    {
        byte[] boot=new byte[12288];"ANDROID!"u8.CopyTo(boot);U32(boot,8,3);U32(boot,12,4);U32(boot,20,1584);U32(boot,40,4);
        "abc"u8.CopyTo(boot.AsSpan(4096));
        Reject<InvalidDataException>(()=>BootImageReader.Read(new MemoryStream(boot[..7])));
        Reject<InvalidDataException>(()=>BootImageReader.Read(new MemoryStream(boot[..1579])));
        Reject<InvalidDataException>(()=>BootImageReader.Read(new MemoryStream(boot[..1580])));
        var bi=BootImageReader.Read(new MemoryStream(boot));
        Assert(bi.Version==4&&bi.Sections.Count==2&&bi.Sections[1].Offset==8192);
        using var outp=new MemoryStream();BootImageReader.CopySection(new MemoryStream(boot),bi.Sections[0],outp,3);
        Assert(outp.ToArray().SequenceEqual("abc"u8.ToArray()));
        // Exercise the common transfer loop over multiple chunks and short reads.
        byte[] large=new byte[2*1024*1024+31];new Random(66).NextBytes(large);
        using(var shortInput=new ShortReadStream(large))
        using(var copied=new MemoryStream())
        {
            BootImageReader.CopySection(shortInput,new("large",7,large.Length-12),copied,large.Length);
            Assert(copied.ToArray().SequenceEqual(large.AsSpan(7,large.Length-12).ToArray()));
            Assert(shortInput.Position==large.Length-5);
            Reject<OperationCanceledException>(()=>BootImageReader.CopySection(shortInput,new("empty",0,0),copied,0,new CancellationToken(true)));
            Reject<InvalidDataException>(()=>BootImageReader.CopySection(shortInput,new("bad",long.MaxValue,1),copied,1));
        }
        var temp=Directory.CreateTempSubdirectory("romforge-boot-extract-");
        try
        {
            string source=Path.Combine(temp.FullName,"boot.img"),dest=Path.Combine(temp.FullName,"kernel");
            File.WriteAllBytes(source,boot);
            var extraction=BootRepacker.Extract(source,bi.Sections[0].Name,dest,3);
            Assert(extraction.Bytes==3&&File.ReadAllBytes(dest).SequenceEqual("abc"u8.ToArray())&&
                extraction.Sha256==Convert.ToHexStringLower(SHA256.HashData("abc"u8)));
            Reject<InvalidDataException>(()=>BootRepacker.Extract(source,bi.Sections[0].Name,dest+".bad",2));
            Assert(!File.Exists(dest+".bad")&&!temp.EnumerateFiles("*.partial").Any());
        }
        finally{temp.Delete(true);}
        Reject<InvalidDataException>(()=>BootImageReader.Read(new MemoryStream(boot[..8193])));
        U32(boot,40,2);Reject<NotSupportedException>(()=>BootImageReader.Read(new MemoryStream(boot)));
        byte[] vendor=new byte[20480];"VNDRBOOT"u8.CopyTo(vendor);U32(vendor,8,4);U32(vendor,12,4096);U32(vendor,24,8);U32(vendor,2096,2128);U32(vendor,2100,40);U32(vendor,2112,108);U32(vendor,2116,1);U32(vendor,2120,108);U32(vendor,2124,4);
        U32(vendor,12288,8);U32(vendor,12296,1);"platform"u8.CopyTo(vendor.AsSpan(12300));
        var vi=BootImageReader.Read(new MemoryStream(vendor));
        Assert(vi.VendorRamdisks.Single().Name=="platform"&&vi.Sections.Count==4);
        U32(vendor,12288,9);Reject<InvalidDataException>(()=>BootImageReader.Read(new MemoryStream(vendor)));
        byte[] dt=new byte[104];BE(dt,0,0xd7b7ab1e);BE(dt,4,104);BE(dt,8,32);BE(dt,12,32);BE(dt,16,1);BE(dt,20,32);BE(dt,24,4096);BE(dt,32,40);BE(dt,36,64);BE(dt,40,123);BE(dt,64,0xd00dfeed);BE(dt,68,40);
        Reject<InvalidDataException>(()=>DtboReader.Read(new MemoryStream(dt[..31])));
        Assert(DtboReader.Read(new MemoryStream(dt)).Entries.Single().Id==123);
        BE(dt,36,63);Reject<InvalidDataException>(()=>DtboReader.Read(new MemoryStream(dt)));
        byte[] ext=new byte[16*1024];U16(ext,1080,0xef53);U32(ext,1024,16);U32(ext,1028,16);U32(ext,1044,1);U32(ext,1056,16);U32(ext,1064,16);U32(ext,1120,0x42);
        U32(ext,2048+8,3);
        int root=3072+128,child=3072+256;
        U16(ext,root,0x41ed);U32(ext,root+4,1024);U16(ext,root+26,2);U32(ext,root+40,6);
        U16(ext,child,0x81a4);U16(ext,child+2,1000);U16(ext,child+24,2000);U32(ext,child+4,3);U16(ext,child+26,1);U32(ext,child+32,0x80000);
        U16(ext,child+40,0xf30a);U16(ext,child+42,1);U16(ext,child+44,4);U16(ext,child+56,1);U32(ext,child+60,7);
        U32(ext,6144,3);U16(ext,6148,1024);ext[6150]=4;ext[6151]=1;"test"u8.CopyTo(ext.AsSpan(6152));"xyz"u8.CopyTo(ext.AsSpan(7168));
        var invalidGroup=(byte[])ext.Clone();U32(invalidGroup,1064,8193);
        Reject<InvalidDataException>(()=>new Ext4Reader(new MemoryStream(invalidGroup)));
        var invalidCount=(byte[])ext.Clone();U32(invalidCount,1024,17);
        Reject<InvalidDataException>(()=>new Ext4Reader(new MemoryStream(invalidCount)));
        var invalidTable=(byte[])ext.Clone();U32(invalidTable,2056,15);
        Reject<InvalidDataException>(()=>new Ext4Reader(new MemoryStream(invalidTable)).ReadInode(1));
        var fs=new Ext4Reader(new MemoryStream(ext));var item=fs.ListDirectory().Single();
        Assert(item.Name=="test"&&item.Inode.Uid==1000&&item.Inode.Gid==2000);
        using var data=new MemoryStream();fs.CopyRegularFile(3,data,3);Assert(data.ToArray().SequenceEqual("xyz"u8.ToArray()));
        Reject<InvalidDataException>(()=>fs.CopyRegularFile(3,new MemoryStream(),2));
        Reject<InvalidDataException>(()=>fs.ReadInode(17));
        using(var counted=new CountingImageStream(ext))
        {
            var cached=new Ext4Reader(counted,cacheMetadata:true);
            var first=cached.ReadInode(3);
            int reads=counted.ReadCalls;
            Assert(cached.ReadInode(3)==first&&counted.ReadCalls==reads);
            cached.ReadInode(2);
            Assert(counted.ReadCalls==reads+1); // group table was already verified
            using var copied=new MemoryStream();cached.CopyRegularFile(3,copied,3);
            Assert(copied.ToArray().SequenceEqual("xyz"u8.ToArray()));
        }
        Reject<OperationCanceledException>(()=>fs.CopyRegularFile(3,new MemoryStream(),3,new CancellationToken(true)));
        // Two contiguous blocks followed by a hole and a final partial block.
        var multi=(byte[])ext.Clone();
        U32(multi,child+4,3075);U16(multi,child+42,2);U16(multi,child+56,2);
        U32(multi,child+64,3);U16(multi,child+68,1);U32(multi,child+72,10);
        Array.Fill(multi,(byte)0x65,7168,2048);
        Array.Fill(multi,(byte)0x76,10240,3);
        using var contiguous=new MemoryStream();
        new Ext4Reader(new MemoryStream(multi)).CopyRegularFile(3,contiguous,3075);
        var expected=new byte[3075];Array.Fill(expected,(byte)0x65,0,2048);Array.Fill(expected,(byte)0x76,3072,3);
        Assert(contiguous.ToArray().SequenceEqual(expected));
        // A two-block directory with the same child under distinct names.
        var two=(byte[])ext.Clone();
        U32(two,root+4,2048);U32(two,root+44,9);
        U32(two,9216,3);U16(two,9220,1024);two[9222]=4;two[9223]=1;"next"u8.CopyTo(two.AsSpan(9224));
        Assert(new Ext4Reader(new MemoryStream(two)).ListDirectory().Select(e=>e.Name).SequenceEqual(new[]{"test","next"}));
        "test"u8.CopyTo(two.AsSpan(9224));
        Reject<InvalidDataException>(()=>new Ext4Reader(new MemoryStream(two)).ListDirectory());
        "next"u8.CopyTo(two.AsSpan(9224));U16(two,9220,1028);
        Reject<InvalidDataException>(()=>new Ext4Reader(new MemoryStream(two)).ListDirectory());
        U32(two,root+44,0);
        Reject<InvalidDataException>(()=>new Ext4Reader(new MemoryStream(two)).ListDirectory());
        Reject<OperationCanceledException>(()=>fs.ListDirectory(token:new CancellationToken(true)));
        // Replace the inline extent with a depth-one index to block 8.
        Array.Clear(ext,child+52,48);U16(ext,child+46,1);U32(ext,child+56,8);
        U16(ext,8192,0xf30a);U16(ext,8194,1);U16(ext,8196,84);U16(ext,8208,1);U32(ext,8212,7);
        using var deep=new MemoryStream();fs.CopyRegularFile(3,deep,3);Assert(deep.ToArray().SequenceEqual("xyz"u8.ToArray()));
        using(var counted=new CountingImageStream((byte[])ext.Clone()))
        {
            var cached=new Ext4Reader(counted,true);
            using var first=new MemoryStream();cached.CopyRegularFile(3,first,3);
            int reads=counted.ReadCalls;
            using var second=new MemoryStream();cached.CopyRegularFile(3,second,3);
            Assert(first.ToArray().SequenceEqual(second.ToArray())&&counted.ReadCalls==reads+1);
            Reject<InvalidDataException>(()=>cached.CopyRegularFile(3,Stream.Null,2));
            Reject<OperationCanceledException>(()=>cached.CopyRegularFile(3,Stream.Null,3,new CancellationToken(true)));
        }
        using(var counted=new CountingImageStream((byte[])ext.Clone()))
        {
            var uncached=new Ext4Reader(counted,false);
            uncached.CopyRegularFile(3,Stream.Null,3);int reads=counted.ReadCalls;
            uncached.CopyRegularFile(3,Stream.Null,3);
            Assert(counted.ReadCalls>reads+1);
        }
        var damaged=(byte[])ext.Clone();U16(damaged,8192,0);
        using(var counted=new CountingImageStream(damaged))
        {
            var cached=new Ext4Reader(counted,true);
            Reject<InvalidDataException>(()=>cached.CopyRegularFile(3,Stream.Null,3));
            int reads=counted.ReadCalls;
            Reject<InvalidDataException>(()=>cached.CopyRegularFile(3,Stream.Null,3));
            Assert(counted.ReadCalls>reads);
        }
        U32(ext,child+56,99);Reject<InvalidDataException>(()=>fs.CopyRegularFile(3,new MemoryStream(),3));
        U16(ext,6148,7);Reject<InvalidDataException>(()=>fs.ListDirectory());
        Console.WriteLine("41 boot, DTBO and EXT checks passed");
    }
}
