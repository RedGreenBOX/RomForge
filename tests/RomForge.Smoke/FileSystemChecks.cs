using System.Buffers.Binary;
using RomForge.Core;

internal static class FileSystemChecks
{
    static void W16(byte[] b,int p,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),v);
    static void W32(byte[] b,int p,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),v);
    static void W64(byte[] b,int p,ulong v)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(p),v);
    static void Assert(bool value){if(!value)throw new Exception("Filesystem assertion failed.");}
    static void Reject<T>(Action action) where T:Exception
    {try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static void Run()
    {
        var ext=new byte[8192];W16(ext,1080,0xef53);W32(ext,1024,16);W32(ext,1028,8);
        W32(ext,1056,8);W32(ext,1064,16);
        var e=FileSystemInspector.Read(new MemoryStream(ext));
        Assert(e.Format=="EXT"&&e.BlockSize==1024&&e.FileSystemBytes==8192);
        W32(ext,1028,9);Reject<InvalidDataException>(()=>FileSystemInspector.Read(new MemoryStream(ext)));
        var img=new byte[16384];W32(img,1024,0xe0f5e1e2);img[1036]=12;W64(img,1040,2);
        W32(img,1060,4);W32(img,1064,1);
        // Root compact flat plain inode: one directory entry in block 2.
        int root=4096;W16(img,root+4,0x41ed);W32(img,root+8,16);W32(img,root+16,2);
        int child=root+32;W16(img,child,4);W16(img,child+4,0x81a4);W32(img,child+8,3);
        W16(img,child+24,1000);W16(img,child+26,2000);"abc"u8.CopyTo(img.AsSpan(child+32));
        W64(img,8192,1);W16(img,8200,12);img[8202]=1;"test"u8.CopyTo(img.AsSpan(8204));
        var fs=new ErofsFlatReader(new MemoryStream(img));
        Assert(fs.RootNid==0&&FileSystemInspector.Read(new MemoryStream(img)).BlockSize==4096);
        var list=fs.ListDirectory(fs.RootNid);
        Assert(list.Count==1&&list[0].Name=="test"&&list[0].Nid==1);
        Assert(list[0].Inode.Uid==1000&&list[0].Inode.Gid==2000&&list[0].Inode.Mode==0x81a4);
        using var output=new MemoryStream();fs.CopyRegularFile(1,output,3);
        Assert(output.ToArray().SequenceEqual("abc"u8.ToArray()));
        Reject<InvalidDataException>(()=>fs.CopyRegularFile(1,new MemoryStream(),2));
        Reject<OperationCanceledException>(()=>fs.CopyRegularFile(1,new MemoryStream(),3,new CancellationToken(true)));
        Reject<ArgumentException>(()=>fs.CopyRegularFile(0,new MemoryStream(),1024));
        Reject<InvalidDataException>(()=>fs.ReadInode(ulong.MaxValue));
        var bad=(byte[])img.Clone();W16(bad,8200,11);
        Reject<InvalidDataException>(()=>new ErofsFlatReader(new MemoryStream(bad)).ListDirectory(0));
        W16(img,child,2);Reject<NotSupportedException>(()=>fs.CopyRegularFile(1,new MemoryStream(),3));
        var modern=(byte[])img.Clone();
        W32(modern,1104,0x80);W64(modern,1136,1);
        Assert(FileSystemInspector.Read(new MemoryStream(modern)).RootNid==1);
        Reject<NotSupportedException>(()=>new ErofsFlatReader(new MemoryStream(modern)));
        Console.WriteLine("14 filesystem checks passed");
    }
}
