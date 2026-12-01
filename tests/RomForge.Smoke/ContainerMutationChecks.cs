using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;

internal static class ContainerMutationChecks
{
    static void Check(bool ok){if(!ok)throw new Exception("Container mutation assertion failed.");}
    static void Reject(Action action)
    {try{action();}catch(InvalidDataException){return;}throw new Exception("Malformed container accepted.");}
    static void Mutate(byte[] seed,int start,int length,int randomSeed,string name,Action<byte[]> scan)
    {
        int accepted=0,rejected=0;
        var random=new Random(randomSeed);
        for(int i=0;i<512;i++)
        {
            var bytes=(byte[])seed.Clone();int at=start+random.Next(length);
            bytes[at]^=(byte)(1<<random.Next(8));
            try{scan(bytes);accepted++;}
            catch(Exception e)when(e is InvalidDataException or NotSupportedException or EndOfStreamException){rejected++;}
            catch(Exception e){throw new Exception($"{name}: seed {randomSeed}, case {i}, offset {at}",e);}
        }
        Check(accepted+rejected==512&&rejected>0);
        Console.WriteLine($"{name}: {accepted} readable, {rejected} rejected.");
    }
    static void RunSparse(byte[] data)
    {
        using var output=new MemoryStream();
        SparseResult? expanded=null;
        byte[]? viewBytes=null;uint viewCrc=0;
        try{expanded=SparseConverter.Expand(new MemoryStream(data),output,16384);}
        catch(Exception e)when(e is InvalidDataException or EndOfStreamException or NotSupportedException){}
        try
        {
            using var view=SparseImageStream.Open(new MemoryStream(data),16384);
            viewBytes=new byte[(int)view.Length];view.ReadExactly(viewBytes);viewCrc=view.Crc32;
        }
        catch(Exception e)when(e is InvalidDataException or EndOfStreamException or NotSupportedException){}
        Check((expanded!=null)==(viewBytes!=null));
        if(expanded==null)throw new InvalidDataException("Both sparse readers rejected mutation.");
        Check(expanded.Crc32==viewCrc&&output.ToArray().SequenceEqual(viewBytes!));
    }
    static byte[] Payload(byte[] manifest)
    {
        byte[] header=new byte[24];
        "CrAU"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(4),2);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(12),(ulong)manifest.Length);
        return header.Concat(manifest).ToArray();
    }
    static void RunSuper(byte[] data)=>SuperMetadataReader.Read(new MemoryStream(data),1);
    public static void Run()
    {
        byte[] raw=new byte[16384];
        new Random(188).NextBytes(raw.AsSpan(0,4096));
        Array.Fill(raw,(byte)0x42,4096,4096);
        using var packed=new MemoryStream();
        SparseConverter.Encode(new MemoryStream(raw),packed);
        var sparse=packed.ToArray();
        RunSparse(sparse);
        Mutate(sparse,0,sparse.Length,1801,"Sparse",RunSparse);
        var super=SuperMetadataChecks.CreateImage();
        RunSuper(super);
        Mutate(super,13312,444,1802,"Super",bytes=>
        {
            // Damage both copies identically; single-copy corruption should fall back.
            bytes.AsSpan(13312,444).CopyTo(bytes.AsSpan(15360));
            RunSuper(bytes);
        });
        // Recompute checksums to reach the actual table validator, not just digest rejection.
        var corrupt=SuperMetadataChecks.CreateImage();
        foreach(int at in new[]{13312,15360})
        {
            var header=corrupt.AsSpan(at,256);var tables=corrupt.AsSpan(at+256,188);
            BinaryPrimitives.WriteUInt64LittleEndian(tables[64..],ulong.MaxValue);
            SHA256.HashData(tables).CopyTo(header[48..]);header.Slice(12,32).Clear();
            SHA256.HashData(header).CopyTo(header[12..]);
        }
        Reject(()=>RunSuper(corrupt));
        var overlapping=SuperMetadataChecks.CreateImage();
        foreach(int at in new[]{13312,15360})
        {
            var header=overlapping.AsSpan(at,256);
            var tables=overlapping.AsSpan(at+256,212);
            tables.Slice(76,112).CopyTo(tables[100..]);
            tables.Slice(52,24).CopyTo(tables[76..]);
            BinaryPrimitives.WriteUInt32LittleEndian(tables[44..],2);
            BinaryPrimitives.WriteUInt32LittleEndian(header[44..],212);
            BinaryPrimitives.WriteUInt32LittleEndian(header[96..],2);
            BinaryPrimitives.WriteUInt32LittleEndian(header[104..],100);
            BinaryPrimitives.WriteUInt32LittleEndian(header[116..],148);
            SHA256.HashData(tables).CopyTo(header[48..]);
            header.Slice(12,32).Clear();SHA256.HashData(header).CopyTo(header[12..]);
        }
        Reject(()=>RunSuper(overlapping));
        var payload=PayloadExtractionChecks.Fixture(0,raw[..4096],raw[..4096]);
        int manifest=(int)BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(12));
        Mutate(payload,0,24+manifest,1803,"Payload inventory",bytes=>PayloadReader.Read(new MemoryStream(bytes)));
        // Oversized uint32 block field, invalid partition name, invalid boolean.
        Reject(()=>PayloadReader.Read(new MemoryStream(Payload([0x18,0x80,0x80,0x80,0x80,0x10,0x6a,3,0x0a,1,65]))));
        Reject(()=>PayloadReader.Read(new MemoryStream(Payload([0x6a,3,0x0a,1,0xff]))));
        Reject(()=>PayloadReader.Read(new MemoryStream(Payload([0x80,1,2,0x6a,3,0x0a,1,65]))));
        for(int i=0;i<64;i++)
        {
            var bad=(byte[])payload.Clone();bad[24+manifest+i*61]^=1;
            Reject(()=>PayloadReader.Extract(new MemoryStream(bad),new MemoryStream(),"system",4096));
        }
        Console.WriteLine("Container mutations: 1536 cases plus 64 RAW integrity failures and targeted bounds.");
    }
}
