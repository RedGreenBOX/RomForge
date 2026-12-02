using System.Security.Cryptography;
using RomForge.Core;
internal static class FixedSuperChecks
{
    static void Check(bool ok){if(!ok)throw new Exception("Fixed super assertion failed.");}
    static async Task Reject<T>(Func<Task> a)where T:Exception{try{await a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
    public static async Task Run()
    {
        var image=SuperMetadataChecks.CreateImage();
        // Both slots have the same explicitly shared mapping.
        image.AsSpan(13312,1024).CopyTo(image.AsSpan(12288,1024));
        image.AsSpan(15360,1024).CopyTo(image.AsSpan(14336,1024));
        var original=SuperMetadataReader.Read(new MemoryStream(image),1);
        void RejectMetadata(SuperMetadata value)
        {
            try{SuperMetadataWriter.Encode(value);}
            catch(InvalidDataException){return;}
            throw new Exception("Invalid super metadata was serialized.");
        }
        var partition=original.Partitions.Single();
        RejectMetadata(original with{Partitions=[partition,partition with{Name="vendor_a"}]});
        RejectMetadata(original with{Groups=[original.Groups[0],original.Groups[0]]});
        RejectMetadata(original with{Devices=[original.Devices[0],original.Devices[0]]});
        RejectMetadata(original with{Partitions=[partition with{Extents=[new(ulong.MaxValue,1,0,0)]}]});
        byte[] payload=Enumerable.Repeat((byte)0x5a,4096).ToArray();
        var dir=Directory.CreateTempSubdirectory("romforge-fixed-super-");
        string P(string n)=>Path.Combine(dir.FullName,n);
        try
        {
            File.WriteAllBytes(P("super.img"),image);File.WriteAllBytes(P("system.img"),payload);
            SuperReplacement replacement=new("system_a",P("system.img"),Hash(payload));
            var r=await FixedSuperBuilder.BuildAsync(P("super.img"),P("output.img"),1,65536,Hash(image),[replacement]);
            byte[] result=File.ReadAllBytes(P("output.img"));
            byte[] expected=(byte[])image.Clone();payload.CopyTo(expected,40*512);
            Check(result.SequenceEqual(expected)&&File.ReadAllBytes(P("super.img")).SequenceEqual(image));
            Check(r.Replacements.Single().AffectedSlots.SequenceEqual(new uint[]{0,1})&&!r.FlashEnabled);
            Check(r.OutputSha256.Equals(Hash(expected),StringComparison.OrdinalIgnoreCase));
            await Reject<IOException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("output.img"),1,65536,Hash(image),[replacement]));
            await Reject<InvalidDataException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("bad.img"),1,65536,new string('0',64),[replacement]));
            await Reject<InvalidDataException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("bad.img"),1,65536,Hash(image),[replacement with{Sha256=new string('0',64)}]));
            await Reject<InvalidDataException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("bad.img"),1,65536,Hash(image),[replacement with{Partition="persist"}]));
            await Reject<InvalidDataException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("bad.img"),1,65536,Hash(image),[replacement,replacement]));
            File.WriteAllBytes(P("short.img"),[1,2,3]);
            await Reject<InvalidDataException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("bad.img"),1,65536,Hash(image),[replacement with{RawImage=P("short.img")}]));
            await Reject<OperationCanceledException>(()=>FixedSuperBuilder.BuildAsync(P("super.img"),P("bad.img"),1,65536,Hash(image),[replacement],new CancellationToken(true)));
            image[14336+900]^=1;File.WriteAllBytes(P("degraded.img"),image);
            await Reject<InvalidDataException>(()=>FixedSuperBuilder.BuildAsync(P("degraded.img"),P("bad.img"),1,65536,Hash(image),[replacement]));
            Check(!File.Exists(P("bad.img"))&&!dir.EnumerateFiles("*.partial").Any());
        }
        finally{dir.Delete(true);}
        Console.WriteLine("12 fixed super builder checks passed");
    }
}
