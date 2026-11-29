using System.Buffers.Binary;
namespace RomForge.Core;

public sealed record DtboEntry(uint Index,uint Offset,uint Size,uint Id,uint Revision,IReadOnlyList<uint> Custom);
public sealed record DtboInfo(uint Version,uint TotalSize,uint PageSize,IReadOnlyList<DtboEntry> Entries);
public static class DtboReader
{
    // Version 0 raw DT table; shared identical ranges are legitimate.
    public static DtboInfo Read(Stream image)
    {
        if(!image.CanRead||!image.CanSeek)throw new ArgumentException("Seekable DTBO required.");
        if(image.Length<32)throw new InvalidDataException("Truncated DT table header.");
        Span<byte> b=stackalloc byte[32];image.Position=0;image.ReadExactly(b);
        if(U32(b,0)!=0xd7b7ab1e)throw new InvalidDataException("Invalid DT table magic.");
        uint total=U32(b,4),header=U32(b,8),entry=U32(b,12),count=U32(b,16),offset=U32(b,20),page=U32(b,24),version=U32(b,28);
        if(version!=0)throw new NotSupportedException("Only DT table v0 supported.");
        ulong end=(ulong)offset+(ulong)entry*count;
        if(header<32||entry<32||entry>4096||offset<header||count==0||count>65536||end>total||total>image.Length||
            page==0||(page&(page-1))!=0)throw new InvalidDataException("Invalid DT table geometry.");
        var entries=new List<DtboEntry>();
        for(uint i=0;i<count;i++)
        {
            image.Position=(long)offset+(long)i*entry;image.ReadExactly(b);
            uint size=U32(b,0),start=U32(b,4);
            if(size<40||start<end||(ulong)start+size>total)throw new InvalidDataException("Invalid DT entry range.");
            var custom=new uint[]{U32(b,16),U32(b,20),U32(b,24),U32(b,28)};
            var record=new DtboEntry(i,start,size,U32(b,8),U32(b,12),Array.AsReadOnly(custom));
            image.Position=start;image.ReadExactly(b);
            uint fdtSize=U32(b,4);
            if(U32(b,0)!=0xd00dfeed||fdtSize<40||fdtSize>size)throw new InvalidDataException("Invalid FDT header.");
            entries.Add(record);
        }
        ulong previousEnd=0;
        foreach(var range in entries.Select(x=>(x.Offset,x.Size)).Distinct().OrderBy(x=>x.Offset))
        {if(range.Offset<previousEnd)throw new InvalidDataException("Overlapping nonidentical DT entries.");previousEnd=(ulong)range.Offset+range.Size;}
        return new(version,total,page,entries.AsReadOnly());
    }
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32BigEndian(b[p..]);
}
