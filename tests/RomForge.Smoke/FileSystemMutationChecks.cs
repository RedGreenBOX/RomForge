using System.Buffers.Binary;
using RomForge.Core;

internal static class FileSystemMutationChecks
{
    static void W16(byte[] b,int at,ushort value)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at),value);
    static void W32(byte[] b,int at,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),value);
    static void W64(byte[] b,int at,ulong value)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at),value);
    static void Check(bool ok){if(!ok)throw new Exception("Filesystem mutation assertion failed.");}
    static void Reject(Action action)
    {
        try{action();}catch(InvalidDataException){return;}
        throw new Exception("Expected malformed filesystem rejection.");
    }
    const int Root=3072+128,Child=3072+256;
    static byte[] Ext()
    {
        byte[] b=new byte[16*1024];
        W16(b,1080,0xef53);W32(b,1024,16);W32(b,1028,16);W32(b,1044,1);
        W32(b,1056,16);W32(b,1064,16);W32(b,1120,0x42);W32(b,2056,3);
        W16(b,Root,0x41ed);W32(b,Root+4,1024);W16(b,Root+26,2);W32(b,Root+40,6);
        W16(b,Child,0x81a4);W32(b,Child+4,3);W16(b,Child+26,1);W32(b,Child+32,0x80000);
        W16(b,Child+40,0xf30a);W16(b,Child+42,1);W16(b,Child+44,4);
        W16(b,Child+56,1);W32(b,Child+60,7);
        W32(b,6144,3);W16(b,6148,1024);b[6150]=4;b[6151]=1;
        "test"u8.CopyTo(b.AsSpan(6152));"xyz"u8.CopyTo(b.AsSpan(7168));
        return b;
    }
    static ImageTreeInventory Scan(byte[] bytes)
    {
        using var source=new MemoryStream(bytes,false);
        var fs=new VirtualImageReader(source);
        return fs.Inventory(16*1024);
    }
    static void Mutate(byte[] seed,(int Start,int Length)[] ranges,int randomSeed,string format)
    {
        var random=new Random(randomSeed);
        int accepted=0,rejected=0;
        for(int i=0;i<512;i++)
        {
            byte[] data=(byte[])seed.Clone();
            var range=ranges[i%ranges.Length];
            int at=range.Start+random.Next(range.Length);
            data[at]^=(byte)(1<<random.Next(8));
            try
            {
                var report=Scan(data);
                Check(report.Entries.Count<=100000&&report.HashedBytes<=16384);
                accepted++;
            }
            catch(Exception error) when(error is InvalidDataException or NotSupportedException or EndOfStreamException)
            {rejected++;}
            catch(Exception error)
            {throw new Exception($"{format} mutation seed={randomSeed}, case={i}, offset={at}",error);}
        }
        Check(accepted+rejected==512&&accepted>0&&rejected>0);
        Console.WriteLine($"{format}: 512 mutations, {accepted} readable, {rejected} rejected.");
    }
    public static void Run()
    {
        var ext=Ext();var erofs=VirtualImageChecks.Erofs((byte)'b');
        Check(Scan(ext).Entries.Count==2&&Scan(erofs).Entries.Count==3);
        var overlap=Ext();
        W32(overlap,Child+4,2048);W16(overlap,Child+42,2);
        W32(overlap,Child+64,1);W16(overlap,Child+68,1);W32(overlap,Child+72,7);
        using(var target=new MemoryStream())
        {
            Reject(()=>new Ext4Reader(new MemoryStream(overlap)).CopyRegularFile(3,target,2048));
            Check(target.Length==0);
        }
        var invalidName=Ext();invalidName[6152]=0xff;
        Reject(()=>Scan(invalidName));
        var cycle=Ext();W32(cycle,6144,2);cycle[6151]=2;
        Reject(()=>Scan(cycle));
        Reject(()=>new VirtualImageReader(new MemoryStream(cycle)).Find("/test"));
        var outside=VirtualImageChecks.Erofs((byte)'b');
        W16(outside,4128,0);W32(outside,4136,8192);W32(outside,4144,3);
        using(var target=new MemoryStream())
        {
            Reject(()=>new ErofsFlatReader(new MemoryStream(outside)).CopyRegularFile(1,target,8192));
            Check(target.Length==0);
        }
        invalidName=VirtualImageChecks.Erofs((byte)'b');invalidName[8216]=0xff;
        Reject(()=>Scan(invalidName));
        cycle=VirtualImageChecks.Erofs((byte)'b');W64(cycle,8192,0);cycle[8202]=2;
        Reject(()=>Scan(cycle));
        Reject(()=>new VirtualImageReader(new MemoryStream(cycle)).Find("/build.prop"));
        Mutate(ext,[(1024,1024),(2048,32),(Root,128),(Child,128),(6144,1024)],1729,"EXT4");
        Mutate(erofs,[(1024,128),(4096,160),(8192,38)],1730,"EROFS");
        foreach(var seed in new[]{ext,erofs})
            foreach(int length in new[]{0,1023,2047,4095,8191,seed.Length-1})
                Reject(()=>Scan(seed[..length]));
        Console.WriteLine("Filesystem bounds, physical overlap, path cycles, invalid names and truncation checks passed.");
    }
}
