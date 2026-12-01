using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using RomForge.Core;

internal static class RomArchiveChecks
{
    private static void Assert(bool ok){if(!ok)throw new Exception("ROM import assertion failed.");}
    private static async Task Reject<T>(Func<Task> action) where T:Exception
    {try{await action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    private static void Zip(string path,params (string Name,byte[] Bytes)[] entries)
    {
        using var zip=new ZipArchive(File.Create(path),ZipArchiveMode.Create);
        foreach(var e in entries){using var stream=zip.CreateEntry(e.Name).Open();stream.Write(e.Bytes);}
    }
    public static async Task Run()
    {
        var root=Directory.CreateTempSubdirectory("romforge-import-test-");
        string P(string name)=>Path.Combine(root.FullName,name);
        byte[] img="ANDROID!"u8.ToArray(),payload="CrAU"u8.ToArray();
        try
        {
            Zip(P("ok.zip"),("images/boot.img",img),("payload.bin",payload),("flash.sh",[1,2]));
            var result=await RomArchiveImporter.ImportAsync(P("ok.zip"),P("ok"),1024);
            Assert(result.Files.Count==2&&File.Exists(P("ok/import.json"))&&!File.Exists(P("ok/flash.sh")));
            Assert(result.Files.Single(x=>x.FileName=="boot.img").Kind==ImageKind.Boot);
            Assert(result.Files.Single(x=>x.FileName=="boot.img").Sha256==Convert.ToHexStringLower(SHA256.HashData(img)));
            await Reject<IOException>(()=>RomArchiveImporter.ImportAsync(P("ok.zip"),P("ok"),1024));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("ok.zip"),P("limit"),9));
            Assert(!Directory.Exists(P("limit")));
            byte[] super=new byte[1024*1024+15];
            BinaryPrimitives.WriteUInt32LittleEndian(super.AsSpan(8192),0x616c4467u);
            Zip(P("super.zip"),("images/super.img",super));
            var large=await RomArchiveImporter.ImportAsync(P("super.zip"),P("super"),super.Length);
            Assert(large.Files.Single().Kind==ImageKind.Super&&large.Files.Single().Sha256==Convert.ToHexStringLower(SHA256.HashData(super)));
            Zip(P("traversal.zip"),("../boot.img",img));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("traversal.zip"),P("traversal"),1024));
            Zip(P("dupe.zip"),("a/boot.img",img),("b/BOOT.img",img));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("dupe.zip"),P("dupe"),1024));
            Zip(P("invalid.zip"),("payload.bin",img));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("invalid.zip"),P("invalid"),1024));
            Zip(P("reserved.zip"),("images/CON.img",img));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("reserved.zip"),P("reserved"),1024));
            Zip(P("crc.zip"),("boot.img",img));
            byte[] badCrc=File.ReadAllBytes(P("crc.zip"));
            int central=-1;
            for(int i=0;i<=badCrc.Length-46;i++)
                if(BinaryPrimitives.ReadUInt32LittleEndian(badCrc.AsSpan(i))==0x02014b50u){central=i;break;}
            Assert(central>=0);badCrc[central+16]^=1;File.WriteAllBytes(P("crc.zip"),badCrc);
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("crc.zip"),P("crc"),1024));
            Zip(P("long.zip"),(new string('a',4096)+"/boot.img",img));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("long.zip"),P("long"),1024));
            using(var zip=new ZipArchive(File.Create(P("link.zip")),ZipArchiveMode.Create))
            {
                var link=zip.CreateEntry("boot.img");link.ExternalAttributes=unchecked((int)0xa1ff0000u);
                using var data=link.Open();data.Write(img);
            }
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("link.zip"),P("link"),1024));
            Zip(P("empty.zip"),("README.txt",img));
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("empty.zip"),P("empty"),1024));
            await Reject<OperationCanceledException>(()=>RomArchiveImporter.ImportAsync(P("ok.zip"),P("cancelled"),1024,new CancellationToken(true)));
            using(var file=File.Create(P("stock.tgz")))
            using(var gz=new GZipStream(file,CompressionMode.Compress))
            using(var tar=new TarWriter(gz))
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,"stock/images/boot.img"){DataStream=new MemoryStream(img)});
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,"stock/flash.sh"){DataStream=new MemoryStream([1,2])});
            }
            var stock=await RomArchiveImporter.ImportAsync(P("stock.tgz"),P("stock"),1024*1024);
            Assert(stock.Files.Count==1&&File.ReadAllBytes(P("stock/boot.img")).SequenceEqual(img));
            var largeLimit=await RomArchiveImporter.ImportAsync(P("stock.tgz"),P("large-limit"),long.MaxValue);
            Assert(largeLimit.Files.Count==1);
            using(var tarFile=File.Create(P("trailing.tar")))
            {
                using(var writer=new TarWriter(tarFile,leaveOpen:true))
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile,"boot.img"){DataStream=new MemoryStream(img)});
                tarFile.WriteByte(0x41);
            }
            await Reject<InvalidDataException>(()=>RomArchiveImporter.ImportAsync(P("trailing.tar"),P("trailing"),1024*1024));
            File.WriteAllBytes(P("raw.img"),img);
            Assert((await RomArchiveImporter.ImportAsync(P("raw.img"),P("raw"),1024)).Files.Count==1);
            Assert(!root.EnumerateDirectories(".romforge-import-*").Any());
        }
        finally{root.Delete(true);}
        Console.WriteLine("21 ROM archive checks passed");
    }
}
