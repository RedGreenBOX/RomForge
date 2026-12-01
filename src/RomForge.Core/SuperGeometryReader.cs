using System.Buffers.Binary;
using System.Security.Cryptography;
namespace RomForge.Core;

public sealed record SuperGeometry(uint MetadataMaxSize,uint MetadataSlotCount,uint LogicalBlockSize,bool BackupUsed,long MetadataRegionEnd);
public static class SuperGeometryReader
{
    // Raw full super only (not sparse or super_empty). Geometry verification does not validate partition tables.
    public static SuperGeometry Read(Stream input)
    {
        if(!input.CanSeek || !input.CanRead) throw new ArgumentException("Seekable stream required.");
        var a=ReadCopy(input,4096,false); var b=ReadCopy(input,8192,true);
        if(a is not null && b is not null && (a with { BackupUsed=true }) != b)
            throw new InvalidDataException("Super geometry copies disagree.");
        return a??b??throw new InvalidDataException("No valid super geometry.");
    }
    private static SuperGeometry? ReadCopy(Stream input,long offset,bool backup)
    {
        if(input.Length<12288 || input.Length<offset+4096) return null;
        var buffer=new byte[4096]; input.Position=offset; input.ReadExactly(buffer);
        if(U32(buffer,0)!=0x616c4467 || U32(buffer,4)!=52) return null;
        var digest=buffer.AsSpan(8,32).ToArray(); buffer.AsSpan(8,32).Clear();
        if(!CryptographicOperations.FixedTimeEquals(digest,SHA256.HashData(buffer.AsSpan(0,52)))) return null;
        uint max=U32(buffer,40), slots=U32(buffer,44), block=U32(buffer,48);
        if(max==0 || max%512!=0 || max>64*1024*1024 || slots==0 || slots>32 || block==0 || block%512!=0) return null;
        ulong available=(ulong)input.Length-12288ul;
        if((ulong)slots>available/(2ul*max)) return null;
        ulong end=12288ul+2ul*max*slots;
        return new(max,slots,block,backup,(long)end);
    }
    private static uint U32(byte[] a,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(offset));
}
