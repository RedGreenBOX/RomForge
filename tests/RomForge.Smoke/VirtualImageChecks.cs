using System.Buffers.Binary;
using RomForge.Core;
internal static class VirtualImageChecks
{
    static void W16(byte[] b,int p,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),v);
    static void W32(byte[] b,int p,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),v);
    static void W64(byte[] b,int p,ulong v)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(p),v);
    static void Check(bool ok){if(!ok)throw new Exception("Virtual image assertion failed.");}
    static void Reject<T>(Action a)where T:Exception{try{a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    internal static byte[] Erofs(byte value)
    {
        byte[] img=new byte[16384];W32(img,1024,0xe0f5e1e2);img[1036]=12;W64(img,1040,3);
        W32(img,1060,4);W32(img,1064,1);
        W16(img,4100,0x41ed);W32(img,4104,38);W32(img,4112,2);
        int file=4128;W16(img,file,4);W16(img,file+4,0x81a4);W32(img,file+8,3);
        img[file+32]=(byte)'a';img[file+33]=(byte)'=';img[file+34]=value;
        int link=4192;W16(img,link,4);W16(img,link+4,0xa1ff);W32(img,link+8,3);"abc"u8.CopyTo(img.AsSpan(link+32));
        W64(img,8192,1);W16(img,8200,24);img[8202]=1;
        W64(img,8204,3);W16(img,8212,34);img[8214]=7;
        "build.prop"u8.CopyTo(img.AsSpan(8216));"link"u8.CopyTo(img.AsSpan(8226));
        return img;
    }
    public static void Run()
    {
        var fs=new VirtualImageReader(new MemoryStream(Erofs((byte)'b')));
        Check(fs.Find("/build.prop")?.Type==0x8000&&fs.Find("/missing")==null);
        Check(fs.ReadBuildProperties().Properties.Get("a")=="b");
        Reject<OperationCanceledException>(()=>fs.Find("/",new CancellationToken(true)));
        Reject<ArgumentNullException>(()=>fs.Find(null!));
        byte[] withSystem=Erofs((byte)'b');
        // Replace the link name with a five-character system entry (regular symlink).
        W32(withSystem,4104,40);
        "system"u8.CopyTo(withSystem.AsSpan(8226));
        Check(new VirtualImageReader(new MemoryStream(withSystem)).ReadBuildProperties().Properties.Get("a")=="b");
        Check(fs.ReadLink(fs.Find("/link")!).SequenceEqual("abc"u8.ToArray()));
        Reject<NotSupportedException>(()=>fs.Find("/link/child"));
        Reject<ArgumentException>(()=>fs.Find("/../build.prop"));
        using(var counted=new CountingImageStream(Erofs((byte)'b')))
        {
            var cached=new VirtualImageReader(counted);
            Check(cached.Find("/build.prop")!=null);
            int reads=counted.ReadCalls;
            Check(cached.Find("/link")!=null&&cached.Find("/missing")==null&&counted.ReadCalls==reads);
            Check(cached.ReadBuildProperties().Properties.Get("a")=="b");
        }
        var a=fs.Inventory(100);
        Check(a.TraversalComplete&&a.Entries.Count==3&&a.Entries.Count(x=>x.Sha256!=null)==2);
        var zero=fs.Inventory(0);Check(zero.Entries.Count(x=>x.ContentStatus=="hash-budget")==2);
        var b=new VirtualImageReader(new MemoryStream(Erofs((byte)'c'))).Inventory(100);
        var diff=ImageTreeComparer.Compare(a,b,a);
        Reject<OperationCanceledException>(()=>ImageTreeComparer.Compare(a,b,a,new CancellationToken(true)));
        Check(diff.Differences.Single(x=>x.Path=="/build.prop").Status=="content-difference");
        Check(ImageTreeComparer.Compare(zero,b,a).Differences.Single(x=>x.Path=="/build.prop").Status=="content-unknown");
        // 256-byte EXT inode with a fast symlink and one inline security xattr.
        byte[] ext=new byte[16*1024];W16(ext,1080,0xef53);W32(ext,1024,16);W32(ext,1028,16);W32(ext,1044,1);
        W32(ext,1056,16);W32(ext,1064,16);W32(ext,1100,1);W16(ext,1112,256);W32(ext,2056,3);
        int inode=3072+256;W16(ext,inode,0xa1ff);W32(ext,inode+4,3);"abc"u8.CopyTo(ext.AsSpan(inode+40));
        W16(ext,inode+128,32);W32(ext,inode+160,0xea020000);int origin=inode+164;
        ext[origin]=7;ext[origin+1]=6;W16(ext,origin+2,80);W32(ext,origin+8,4);"selinux"u8.CopyTo(ext.AsSpan(origin+16));"test"u8.CopyTo(ext.AsSpan(origin+80));
        var reader=new Ext4Reader(new MemoryStream(ext));
        Check(reader.ReadSymbolicLink(2).SequenceEqual("abc"u8.ToArray()));
        var xattr=reader.ReadInlineXattrs(2);Check(xattr.Inline.Single().NamespaceIndex==6&&xattr.Inline.Single().ValueBase64=="dGVzdA=="&&!xattr.ExternalBlockPresent);
        W16(ext,origin+2,4);Reject<InvalidDataException>(()=>reader.ReadInlineXattrs(2));
        var dir=Directory.CreateTempSubdirectory("romforge-sparse-browser-");
        try
        {
            string source=Path.Combine(dir.FullName,"erofs.img"),outPath=Path.Combine(dir.FullName,"build.prop");
            using(var packed=File.Create(source))SparseConverter.Encode(new MemoryStream(Erofs((byte)'b')),packed);
            Check(ImageBrowser.List(source,"/").Children.Count==2);
            Check(ImageBrowser.Inspect(source,"/build.prop").Text=="a=b");
            var exported=ImageBrowser.Extract(source,"/build.prop",outPath,3);
            Check(exported.Bytes==3&&File.ReadAllText(outPath)=="a=b");
            var session=new ImageBrowserSession(source);
            try
            {
                Check(session.List("/").Children.Count==2);
                using(var canceled=new CancellationTokenSource())
                {
                    canceled.Cancel();
                    Reject<OperationCanceledException>(()=>session.List("/",canceled.Token));
                }
                Check(session.Inspect("/build.prop").Text=="a=b");
                string sessionOutput=Path.Combine(dir.FullName,"session-output");
                Check(session.Extract("/build.prop",sessionOutput,3).Sha256==exported.Sha256);
                Check(File.ReadAllText(sessionOutput)=="a=b");
            }
            finally{session.Dispose();}
            Reject<ObjectDisposedException>(()=>session.List("/"));
            using(var refresh=new ImageBrowserSession(source))
                Check(refresh.List("/").Children.Count==2);
            using(var image=FileSystemImage.OpenRead(source))
            {
                string workspace=Path.Combine(dir.FullName,"workspace");
                var saved=ImageWorkspace.Export(image,workspace,100);
                var observed=ImageWorkspace.Observe(image,100);
                string manifestPath=Path.Combine(workspace,"workspace.json");
                string original=File.ReadAllText(manifestPath);
                foreach(string invalid in new[]{"/a//b","/a/","/./b","/a/../b","//"})
                {
                    File.WriteAllText(manifestPath,original.Replace("\"/build.prop\"","\""+invalid+"\""));
                    Reject<InvalidDataException>(()=>ImageWorkspace.ReadManifest(workspace));
                }
                File.WriteAllText(manifestPath,original);
                Check(ImageWorkspace.ReadManifest(workspace).Entries.Count==saved.Entries.Count);
                var match=WorkspaceRoundtrip.Compare(saved,observed);
                Check(match.ObservedMatch&&match.DifferenceCount==0&&match.UnknownCount==0&&observed.ContentBytes==saved.ContentBytes);
                Check(observed.Entries.All(e=>e.Blob==null)&&observed.Entries.Single(e=>e.Path=="/link").LinkBase64=="YWJj");
                var bounded=ImageWorkspace.Observe(image,0);
                Check(!WorkspaceRoundtrip.Compare(saved,bounded).ObservedMatch&&bounded.Entries.Single(e=>e.Path=="/build.prop").ContentStatus=="budget");
                Reject<OperationCanceledException>(()=>ImageWorkspace.Observe(image,100,new CancellationToken(true)));
                var different=ImageWorkspace.Observe(new MemoryStream(Erofs((byte)'c')),100);
                Check(WorkspaceRoundtrip.Compare(saved,different).Differences.Any(e=>e.Path=="/build.prop"&&e.Field=="content"&&e.Status=="different"));
            }
            Reject<InvalidDataException>(()=>FileSystemImage.OpenRead(source,maxSparseBytes:1024));
        }
        finally{dir.Delete(true);}
        Console.WriteLine("40 virtual filesystem checks passed");
    }
}
