using System.Security.Cryptography;
using System.Text.Json;
using RomForge.Core;

internal static class ReferenceImageChecks
{
    static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    static void Check(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
    static string P(string root,string name)=>Path.Combine(root,name);
    internal static async Task Generate(string directory)
    {
        string root=Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        Check(!Directory.EnumerateFileSystemEntries(root).Any(),"Reference fixture directory must be empty.");
        string source=Directory.CreateDirectory(P(root,"source")).FullName;
        byte[] repeat=Enumerable.Repeat((byte)0x41,65536).ToArray();
        byte[] mixed=new byte[16384];
        new Random(1984).NextBytes(mixed.AsSpan(0,4096));
        Array.Fill(mixed,(byte)0x42,4096,4096);
        byte[] small="romforge-reference\n"u8.ToArray();
        var content=new (string Name,byte[] Bytes)[]{("repeat",repeat),("mixed",mixed),("small",small),("empty",[])};
        foreach(var item in content)File.WriteAllBytes(P(source,item.Name),item.Bytes);
        string Workspace(string format)
        {
            string workspace=Directory.CreateDirectory(P(root,format)).FullName;
            string blobs=Directory.CreateDirectory(P(workspace,"blobs")).FullName;
            var rows=new List<WorkspaceEntry>{new("/",new("",1,0x41ed,0,0,0),null,null,null,[],"directory","read")};
            int id=2;
            foreach(var item in content)
            {
                string blob=$"{id:D8}.bin";
                File.WriteAllBytes(P(blobs,blob),item.Bytes);
                rows.Add(new("/"+item.Name,new(item.Name,(ulong)id++,0x81a4,1000,2000,(ulong)item.Bytes.Length),
                    blob,Hash(item.Bytes),null,[],"exported","read"));
            }
            File.WriteAllText(P(workspace,"workspace.json"),JsonSerializer.Serialize(new WorkspaceManifest(
                1,format,true,content.Sum(x=>(long)x.Bytes.Length),rows,false),new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return workspace;
        }
        const long budget=16*1024*1024;
        string ext=Workspace("EXT"),erofs=Workspace("EROFS");
        string extHash=Hash(File.ReadAllBytes(P(ext,"workspace.json"))),erofsHash=Hash(File.ReadAllBytes(P(erofs,"workspace.json")));
        NativeExt4Writer.Build(ext,P(root,"native-ext4.img"),new(1,extHash,budget,budget,0));
        NativeExt4Writer.Build(ext,P(root,"native-ext4-checksums.img"),new(1,extHash,budget,budget,0,true,true,true));
        NativeErofsWriter.Build(erofs,P(root,"native-erofs.img"),new(1,erofsHash,budget,budget,0));
        NativeErofsWriter.Build(erofs,P(root,"native-erofs-lz4.img"),new(1,erofsHash,budget,budget,0,"lz4",true,true));
        File.WriteAllBytes(P(root,"sparse-raw.img"),mixed);
        SparseConverter.EncodeFile(P(root,"sparse-raw.img"),P(root,"native-sparse.img"));
        // Expand the known metadata fixture into a realistic aligned full Super.
        byte[] seed=SuperMetadataChecks.CreateImage();
        var metadata=SuperMetadataReader.Read(new MemoryStream(seed),1);
        byte[] super=new byte[4*1024*1024];
        seed.AsSpan(0,12288).CopyTo(super);
        var partition=metadata.Partitions.Single() with {Extents=[new(8,0,2048,0)]};
        var device=metadata.Devices.Single() with{SizeBytes=(ulong)super.Length,FirstLogicalSector=2048,AlignmentBytes=1048576};
        byte[] slot=SuperMetadataWriter.Encode(metadata with{Devices=[device],Partitions=[partition]});
        foreach(int at in new[]{12288,13312,14336,15360})slot.CopyTo(super,at);
        byte[] payload=mixed[..4096];
        byte[] original=(byte[])payload.Clone();original[0]^=0xff;original[^1]^=0xff;
        original.CopyTo(super,1048576);
        File.WriteAllBytes(P(root,"original-partition.img"),original);
        File.WriteAllBytes(P(root,"super-source.img"),super);
        File.WriteAllBytes(P(root,"partition.img"),payload);
        await FixedSuperBuilder.BuildAsync(P(root,"super-source.img"),P(root,"native-super.img"),0,super.Length,
            Hash(super),[new("system_a",P(root,"partition.img"),Hash(payload))]);
        Check(File.ReadAllBytes(P(root,"super-source.img")).SequenceEqual(super),"Super source changed.");
        Check(!original.SequenceEqual(payload),"Replacement fixture must differ from original.");
        File.WriteAllBytes(P(root,"avb-raw.img"),mixed);
        Console.WriteLine("Synthetic reference fixtures generated.");
    }
    internal static async Task Read(string kind,string directory)
    {
        string root=Path.GetFullPath(directory);
        if(kind is "ext4" or "erofs")
        {
            using var image=File.OpenRead(P(root,"reference-"+kind+".img"));
            var fs=new VirtualImageReader(image);
            foreach(string name in new[]{"repeat","mixed","small","empty"})
            {
                var node=fs.Find("/"+name)??throw new InvalidDataException("Missing reference file: "+name);
                byte[] expected=File.ReadAllBytes(P(root,"source/"+name));
                using var output=new MemoryStream();fs.CopyFile(node,output,expected.Length);
                Check(output.ToArray().SequenceEqual(expected),"Reference content mismatch: "+name);
            }
        }
        else if(kind=="sparse")
        {
            byte[] expected=File.ReadAllBytes(P(root,"sparse-raw.img"));
            using var source=File.OpenRead(P(root,"reference-sparse.img"));
            using var output=new MemoryStream();
            SparseConverter.Expand(source,output,expected.Length);
            Check(output.ToArray().SequenceEqual(expected),"Reference sparse expansion mismatch.");
            source.Position=0;
            using var view=SparseImageStream.Open(source,expected.Length,leaveOpen:true);
            byte[] bytes=new byte[expected.Length];view.ReadExactly(bytes);
            Check(view.Length==bytes.Length&&bytes.SequenceEqual(expected),"Reference sparse virtual view mismatch.");
        }
        else if(kind=="super")
        {
            using var source=File.OpenRead(P(root,"reference-super.img"));
            var metadata=SuperMetadataReader.Read(source,0);
            var partition=metadata.Partitions.Single(x=>x.Name=="system_a");
            using var output=new MemoryStream();
            await SuperPartitionExtractor.CopyAsync(source,partition,output);
            Check(output.ToArray().SequenceEqual(File.ReadAllBytes(P(root,"partition.img"))),"Reference Super partition mismatch.");
        }
        else if(kind=="avb")
        {
            string pin=Hash(File.ReadAllBytes(P(root,"avb-public.bin")));
            var result=AvbVerifier.Verify(P(root,"reference-vbmeta.img"),"system",P(root,"avb-raw.img"),pin,1024*1024);
            Check(result.SignatureStatus=="rsa-signature-matches-pinned-key"&&result.ContentStatus=="digest-matches"&&!result.FlashEnabled,
                "Reference AVB verification mismatch.");
            void RejectSignature(Action action)
            {
                try{action();}catch(CryptographicException){return;}
                throw new InvalidDataException("Invalid AVB trust or content accepted.");
            }
            string metadata=P(root,"reference-vbmeta.img"),raw=P(root,"avb-raw.img");
            string wrongPin=(pin[0]=='0'?"1":"0")+pin[1..];
            RejectSignature(()=>AvbVerifier.Verify(metadata,"system",raw,wrongPin,1024*1024));
            byte[] altered=File.ReadAllBytes(raw);altered[0]^=1;
            string changed=P(root,"avb-corrupt.img");File.WriteAllBytes(changed,altered);
            RejectSignature(()=>AvbVerifier.Verify(metadata,"system",changed,pin,1024*1024));
        }
        else throw new ArgumentException("Unknown reference check.");
        Console.WriteLine("Reference "+kind+" verification passed.");
    }
}
