using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;
internal static class AvbBudgetChecks
{
    static void W32(byte[] b,int p,uint v)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p),v);
    static void W64(byte[] b,int p,ulong v)=>BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(p),v);
    static void Check(bool ok){if(!ok)throw new Exception("AVB/budget check failed.");}
    static void Reject<T>(Action a)where T:Exception{try{a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static void Run()
    {
        // CRC32C independent bitwise reference, all tail lengths and nonzero initial states.
        static uint Reference(uint crc,ReadOnlySpan<byte> data)
        {
            foreach(byte b in data)
            {
                crc^=b;
                for(int bit=0;bit<8;bit++)crc=(crc>>1)^((crc&1)!=0?0x82f63b78u:0);
            }
            return crc;
        }
        Check(~Ext4Checksums.Update(uint.MaxValue,"123456789"u8)==0xe3069283u);
        var random=new Random(412);
        byte[] crcData=new byte[8193];random.NextBytes(crcData);
        foreach(int length in new[]{0,1,2,3,4,5,7,8,9,15,16,17,4095,4096,8191})
        {
            const uint seed=0x789abcde;
            Check(Ext4Checksums.Update(seed,crcData.AsSpan(1,length))==Reference(seed,crcData.AsSpan(1,length)));
        }
        byte[] unsigned=new byte[448];"AVB0"u8.CopyTo(unsigned);W32(unsigned,4,1);W64(unsigned,20,192);
        W64(unsigned,104,136);W64(unsigned,112,7);W32(unsigned,124,2);
        W64(unsigned,256,2);W64(unsigned,264,120);W64(unsigned,272,4096);W32(unsigned,312,4);
        "boot"u8.CopyTo(unsigned.AsSpan(388));
        var avb=AvbInspector.Read(new MemoryStream(unsigned));
        Reject<OperationCanceledException>(()=>AvbInspector.Read(new MemoryStream(unsigned),new CancellationToken(true)));
        unsigned[388]=0xff;Reject<InvalidDataException>(()=>AvbInspector.Read(new MemoryStream(unsigned)));unsigned[388]=(byte)'b';
        Check(avb.DigestStatus=="unsigned"&&avb.RollbackIndex==7&&avb.RollbackLocation==2&&avb.SignatureStatus=="not-verified");
        Check(avb.Descriptors.Single().Partition=="boot"&&avb.Descriptors.Single().ImageBytes==4096);
        byte[] footer=new byte[4096];unsigned.CopyTo(footer,1024);int f=4032;"AVBf"u8.CopyTo(footer.AsSpan(f));
        W32(footer,f+4,1);W64(footer,f+12,512);W64(footer,f+20,1024);W64(footer,f+28,448);
        Check(AvbInspector.Read(new MemoryStream(footer)).OriginalBytes==512);
        W64(footer,f+20,4000);Reject<InvalidDataException>(()=>AvbInspector.Read(new MemoryStream(footer)));
        W64(unsigned,264,121);Reject<InvalidDataException>(()=>AvbInspector.Read(new MemoryStream(unsigned)));W64(unsigned,264,120);
        W64(unsigned,104,200);Reject<InvalidDataException>(()=>AvbInspector.Read(new MemoryStream(unsigned)));W64(unsigned,104,136);
        byte[] signed=new byte[256+320+64];"AVB0"u8.CopyTo(signed);W32(signed,4,1);W64(signed,12,320);W64(signed,20,64);W32(signed,28,1);
        W64(signed,40,32);W64(signed,48,32);W64(signed,56,256);W64(signed,72,64);
        SHA256.HashData(signed.AsSpan(0,256).ToArray().Concat(signed.AsSpan(576,64).ToArray()).ToArray()).CopyTo(signed,256);
        Check(AvbInspector.Read(new MemoryStream(signed)).DigestStatus=="embedded-digest-matches");
        signed[639]^=1;Check(AvbInspector.Read(new MemoryStream(signed)).DigestStatus=="embedded-digest-mismatch");
        W64(signed,48,0);Reject<InvalidDataException>(()=>AvbInspector.Read(new MemoryStream(signed)));W64(signed,48,32);
        W64(signed,88,8);Reject<InvalidDataException>(()=>AvbInspector.Read(new MemoryStream(signed)));W64(signed,88,0);
        var geometry=new SuperGeometry(1024,2,4096,false,16384);
        var meta=new SuperMetadata(0,false,10,2,1,geometry,[new("super",65536,40,4096,0,0)],
            [new("main",16384,4096,0)],[new("system_a","main",1,4096,[new(8,0,40,0)])]);
        var result=SuperBudgetPlanner.Analyze(meta,new Dictionary<string,ulong>{{"system_a",4097}},4096);
        Check(result.AggregateFits&&result.RequestedBytes==8192&&result.ReservedBytes==4096&&!result.AllocationVerified&&!result.ExportAllowed);
        Check(!SuperBudgetPlanner.Analyze(meta,new Dictionary<string,ulong>{{"system_a",17000}},0).AggregateFits);
        Check(!SuperBudgetPlanner.Analyze(meta,new Dictionary<string,ulong>(),65536).AggregateFits);
        Reject<InvalidDataException>(()=>SuperBudgetPlanner.Analyze(meta,new Dictionary<string,ulong>{{"other",4096}},0));
        var overlap=meta with{Partitions=[meta.Partitions[0],new("vendor_a","main",1,4096,[new(8,0,44,0)])]};
        Reject<InvalidDataException>(()=>SuperBudgetPlanner.Analyze(overlap,new Dictionary<string,ulong>(),0));
        var metadataOverlap=meta with{Devices=[meta.Devices[0] with{FirstLogicalSector=8}]};
        Reject<InvalidDataException>(()=>SuperBudgetPlanner.Analyze(metadataOverlap,new Dictionary<string,ulong>(),0));
        Reject<NotSupportedException>(()=>SuperExtentAllocator.Allocate(metadataOverlap,new Dictionary<string,ulong>(),0));
                var mutationRandom=new Random(1904);int rejected=0;
        for(int i=0;i<512;i++)
        {
            byte[] mutation=(byte[])unsigned.Clone();
            int at=mutationRandom.Next(mutation.Length);mutation[at]^=(byte)(1<<mutationRandom.Next(8));
            try{AvbInspector.Read(new MemoryStream(mutation));}
            catch(Exception e)when(e is InvalidDataException or NotSupportedException or EndOfStreamException){rejected++;}
            catch(Exception e){throw new Exception($"AVB mutation {i}, offset {at}",e);}
        }
        Check(rejected>0);
        Console.WriteLine("AVB, CRC32C, super budget checks and 512 AVB mutations passed");
    }
}
