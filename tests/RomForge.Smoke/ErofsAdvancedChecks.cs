using System.Buffers.Binary;
using RomForge.Core;
internal static class ErofsAdvancedChecks
{
    static void W16(byte[] b,int p,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),v);
    static void W32(byte[] b,int p,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),v);
    static void W64(byte[] b,int p,ulong v)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(p),v);
    static void Check(bool ok){if(!ok)throw new Exception("EROFS advanced assertion failed.");}
    static void Reject<T>(Action a)where T:Exception{try{a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static void Run()
    {
        byte[] img=new byte[6*4096];
        W32(img,1024,0xe0f5e1e2);img[1036]=12;W64(img,1040,1);
        W32(img,1060,6);W32(img,1064,1);W32(img,1068,4);W32(img,1104,1);
        int inode=4096;
        W16(img,inode,2);W16(img,inode+2,8);W16(img,inode+4,0x81a4);W32(img,inode+8,14);
        // 40-byte xattr body: header, one shared ID, 24-byte inline entry.
        int x=inode+32;img[x+4]=1;W32(img,x+12,0);
        img[x+16]=7;img[x+17]=6;W16(img,x+18,12);"selinux"u8.CopyTo(img.AsSpan(x+20));"test-context"u8.CopyTo(img.AsSpan(x+27));
        int shared=4*4096;img[shared]=3;img[shared+1]=1;W16(img,shared+2,1);"tag"u8.CopyTo(img.AsSpan(shared+4));img[shared+7]=42;
        int map=inode+72;int index=map+16;
        W16(img,index,1);W32(img,index+4,3);
        byte[] lz=[0x14,97,1,0,0x50,98,99,100,101,102];
        lz.CopyTo(img,4*4096-lz.Length);
        var fs=new ErofsFlatReader(new MemoryStream(img));
        var attrs=fs.ReadXattrs(0);
        Check(attrs.Count==2&&attrs[0].Shared&&attrs[0].ValueBase64=="Kg==");
        Check(attrs[1].NameHex=="73656c696e7578"&&attrs[1].ValueBase64==Convert.ToBase64String("test-context"u8));
        var clusters=fs.ReadLegacyClusters(0);
        Check(clusters.Count==1&&clusters[0].Compressed&&clusters[0].DecodedBytes==14);
        using var data=new MemoryStream();fs.CopyRegularFile(0,data,14);
        Check(data.ToArray().SequenceEqual("aaaaaaaaabcdef"u8.ToArray()));
        Reject<InvalidDataException>(()=>fs.CopyRegularFile(0,new MemoryStream(),13));
        using(var counted=new CountingImageStream((byte[])img.Clone()))
        {
            var cached=new ErofsFlatReader(counted,true);
            using var first=new MemoryStream();cached.CopyRegularFile(0,first,14);
            int reads=counted.ReadCalls;
            using var second=new MemoryStream();cached.CopyRegularFile(0,second,14);
            Check(first.ToArray().SequenceEqual(second.ToArray())&&counted.ReadCalls==reads);
            Reject<InvalidDataException>(()=>cached.CopyRegularFile(0,new MemoryStream(),13));
            Reject<OperationCanceledException>(()=>cached.CopyRegularFile(0,new MemoryStream(),14,new CancellationToken(true)));
        }
        using(var counted=new CountingImageStream((byte[])img.Clone()))
        {
            var uncached=new ErofsFlatReader(counted,false);
            uncached.CopyRegularFile(0,Stream.Null,14);int reads=counted.ReadCalls;
            uncached.CopyRegularFile(0,Stream.Null,14);
            Check(counted.ReadCalls>reads);
        }
        var corrupt=(byte[])img.Clone();Array.Clear(corrupt,3*4096,4096);
        using(var counted=new CountingImageStream(corrupt))
        {
            var cached=new ErofsFlatReader(counted,true);
            Reject<InvalidDataException>(()=>cached.CopyRegularFile(0,Stream.Null,14));
            int reads=counted.ReadCalls;
            Reject<InvalidDataException>(()=>cached.CopyRegularFile(0,Stream.Null,14));
            Check(counted.ReadCalls>reads);
        }
        W16(img,map+4,2);Reject<NotSupportedException>(()=>fs.ReadLegacyClusters(0));W16(img,map+4,0);
        W16(img,index+2,1);Reject<InvalidDataException>(()=>fs.ReadLegacyClusters(0));W16(img,index+2,0);
        W32(img,index+4,6);Reject<InvalidDataException>(()=>fs.ReadLegacyClusters(0));W32(img,index+4,3);
        img[x+17]=128;Reject<NotSupportedException>(()=>fs.ReadXattrs(0));img[x+17]=6;
        img[x+4]=100;Reject<InvalidDataException>(()=>fs.ReadXattrs(0));img[x+4]=1;
        var inventory=new ImageTreeInventory([new("/x",new("x",1,0x81a4,0,0,3),"abc","hashed")],true,3);
        var coverage=MetadataCoverage.Assess(inventory);
        Check(coverage.Total==1&&coverage.Incomplete==1&&!coverage.RebuildAllowed);
        Console.WriteLine("11 EROFS and metadata coverage checks passed");
    }
}
