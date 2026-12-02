using System.Security.Cryptography;
using System.Text.Json;
using RomForge.Core;

internal static class NativeWriterChecks
{
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static void Run()
    {
        var temp=Directory.CreateTempSubdirectory("romforge-native-");
        try
        {
            byte[] repeated=Enumerable.Repeat((byte)0x41,16384).ToArray();
            byte[] shortFile="abc"u8.ToArray();
            string Workspace(string format)
            {
                string path=Directory.CreateDirectory(Path.Combine(temp.FullName,format)).FullName;
                string blobs=Directory.CreateDirectory(Path.Combine(path,"blobs")).FullName;
                var rows=new List<WorkspaceEntry>{new("/",new("",1,0x41ed,0,0,0),null,null,null,[],"directory","read")};
                void Add(string name,byte[] data,ulong id)
                {
                    string blob=$"{id:D8}.bin";
                    File.WriteAllBytes(Path.Combine(blobs,blob),data);
                    rows.Add(new("/"+name,new(name,id,0x81a4,1000,2000,(ulong)data.Length),blob,Hash(data),null,[],"exported","read"));
                }
                Add("repeat",repeated,2);Add("small",shortFile,3);Add("empty",[],4);
                // Force multiple directory blocks, with identical filenames on both formats.
                for(int i=0;i<300;i++)Add("entry_"+i.ToString("D4"),[],(ulong)i+5);
                File.WriteAllText(Path.Combine(path,"workspace.json"),JsonSerializer.Serialize(
                    new WorkspaceManifest(1,format,true,repeated.Length+shortFile.Length,rows,false),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                return path;
            }
            void Verify(string path)
            {
                using var stream=File.OpenRead(path);
                var reader=new VirtualImageReader(stream);
                if(reader.List(reader.Root).Count!=303||reader.Find("/entry_0299")==null)
                    throw new Exception("Multi-block directory mismatch.");
                foreach(var (name,expected) in new (string,byte[])[]{("repeat",repeated),("small",shortFile),("empty",[])})
                {
                    var node=reader.Find("/"+name)??throw new Exception("Missing "+name);
                    if(node.Uid!=1000||node.Gid!=2000||node.Mode!=0x81a4)throw new Exception("Metadata mismatch.");
                    using var result=new MemoryStream();
                    reader.CopyFile(node,result,expected.Length);
                    if(!result.ToArray().SequenceEqual(expected))throw new Exception("Content mismatch: "+name);
                }
            }
            string ext=Workspace("EXT"),erofs=Workspace("EROFS");
            string Digest(string path)=>Hash(File.ReadAllBytes(Path.Combine(path,"workspace.json")));
            const long budget=2*1024*1024;
            string extImage=Path.Combine(temp.FullName,"ext.img");
            NativeExt4Writer.Build(ext,extImage,new(1,Digest(ext),budget,budget,0));
            Verify(extImage);
            string sparseExt=Path.Combine(temp.FullName,"ext.sparse.img");
            SparseConverter.EncodeFile(extImage,sparseExt);
            using(var virtualExt=FileSystemImage.OpenRead(sparseExt))
            {
                var fs=new VirtualImageReader(virtualExt);
                var node=fs.Find("/repeat")??throw new Exception("Sparse EXT4 file missing.");
                using var copied=new MemoryStream();fs.CopyFile(node,copied,repeated.Length);
                if(!copied.ToArray().SequenceEqual(repeated))throw new Exception("Sparse EXT4 mismatch.");
            }
            string extChecksummed=Path.Combine(temp.FullName,"ext-checksummed.img");
            NativeExt4Writer.Build(ext,extChecksummed,new(1,Digest(ext),budget,budget,0,true,true,true));
            Verify(extChecksummed);
            string extAgain=Path.Combine(temp.FullName,"ext-again.img");
            NativeExt4Writer.Build(ext,extAgain,new(1,Digest(ext),budget,budget,0,true,true,true));
            if(!SHA256.HashData(File.ReadAllBytes(extChecksummed)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(extAgain))))
                throw new Exception("EXT4 deterministic output mismatch.");
            string flat=Path.Combine(temp.FullName,"flat.img");
            NativeErofsWriter.Build(erofs,flat,new(1,Digest(erofs),budget,budget,0));
            Verify(flat);
            string compressed=Path.Combine(temp.FullName,"compressed.img");
            NativeErofsWriter.Build(erofs,compressed,new(1,Digest(erofs),budget,budget,0,"lz4",true,true));
            Verify(compressed);
            foreach(var (workspace,backend,format,compression) in new[]{
                (ext,"native-ext4","ext4","none"),(erofs,"native-erofs","erofs","lz4")})
            {
                string output=Path.Combine(temp.FullName,backend+"-rebuild");
                var rebuilt=PartitionRebuilder.BuildAsync(workspace,output,
                    new(1,"system_a",Digest(workspace),format,"/system",budget,budget,compression,null,null,backend))
                    .GetAwaiter().GetResult();
                if(!rebuilt.ObservedMatch||rebuilt.Comparison.DifferenceCount!=0||rebuilt.Comparison.UnknownCount!=0)
                    throw new Exception("Observation-only rebuild mismatch.");
                string observed=Path.Combine(output,"observed");
                var ledger=ImageWorkspace.ReadManifest(observed);
                if(Directory.Exists(Path.Combine(observed,"blobs"))||
                    ledger.Entries.Any(e=>e.Node.Type==0x8000&&(e.Blob!=null||e.Sha256==null||e.ContentStatus!="observed")))
                    throw new Exception("Unexpected observation blobs or missing evidence.");
                Verify(Path.Combine(output,rebuilt.ImageFile));
            }
            foreach(var (workspace,format) in new[]{(ext,"EXT"),(erofs,"EROFS")})
            {
                string manifestPath=Path.Combine(workspace,"workspace.json");
                string original=File.ReadAllText(manifestPath);
                var manifest=ImageWorkspace.ReadManifest(workspace);
                string failed=Path.Combine(temp.FullName,format+"-invalid.img");
                foreach(var attribute in new WorkspaceXattr[]{new(6,"73656c696e7578",new string('A',6000)),new(6,"zz","AA=="),null!})
                {
                    var entries=manifest.Entries.ToArray();entries[0]=entries[0] with{Xattrs=[attribute]};
                    File.WriteAllText(manifestPath,JsonSerializer.Serialize(manifest with{Entries=entries},new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                    try
                    {
                        if(format=="EXT")NativeExt4Writer.Build(workspace,failed,new(1,Digest(workspace),budget,budget,0));
                        else NativeErofsWriter.Build(workspace,failed,new(1,Digest(workspace),budget,budget,0));
                        throw new Exception("Invalid writer metadata accepted.");
                    }
                    catch(InvalidDataException){}
                    if(File.Exists(failed)||Directory.EnumerateFiles(temp.FullName,"*.partial").Any())
                        throw new Exception("Failed writer published output.");
                }
                File.WriteAllText(manifestPath,original);
            }
            Console.WriteLine("Native image roundtrips, rebuilds and 6 invalid metadata cases passed");
        }
        finally{temp.Delete(true);}
    }
}
