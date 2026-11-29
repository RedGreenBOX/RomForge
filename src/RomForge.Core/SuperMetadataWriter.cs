using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

/// <summary>Serializes liblp v10.0–10.2 metadata into a complete padded slot copy.</summary>
public static class SuperMetadataWriter
{
    public static byte[] Encode(SuperMetadata m)
    {
        if(m.MajorVersion!=10||m.MinorVersion>2||m.Geometry.MetadataMaxSize>16*1024*1024||
            m.Geometry.MetadataMaxSize<512||m.Geometry.MetadataMaxSize%512!=0)
            throw new NotSupportedException("Unsupported metadata version or slot size.");
        if(m.MinorVersion<2&&m.HeaderFlags!=0)throw new InvalidDataException("Header flags require v10.2.");
        if(m.Devices.Count==0||m.Groups.Count==0)throw new InvalidDataException("Missing devices/groups.");
        var groupIndex=m.Groups.Select((g,i)=>(g.Name,i)).ToDictionary(x=>x.Name,x=>x.i,StringComparer.Ordinal);
        var names=new HashSet<string>(StringComparer.Ordinal);
        int header=m.MinorVersion==2?256:128;
        long extentCount=m.Partitions.Sum(p=>(long)p.Extents.Count);
        long bytes=checked(52L*m.Partitions.Count+24L*extentCount+48L*m.Groups.Count+64L*m.Devices.Count);
        if(bytes+header>m.Geometry.MetadataMaxSize)throw new InvalidDataException("Metadata slot capacity exceeded.");
        byte[] buffer=new byte[(int)m.Geometry.MetadataMaxSize];
        Span<byte> h=buffer.AsSpan(0,header),tables=buffer.AsSpan(header,(int)bytes);
        W32(h,0,0x414c5030);W16(h,4,m.MajorVersion);W16(h,6,m.MinorVersion);W32(h,8,(uint)header);W32(h,44,(uint)bytes);
        if(m.MinorVersion==2)W32(h,128,m.HeaderFlags);
        int partSize=52*m.Partitions.Count,extentSize=checked((int)extentCount*24),groupSize=48*m.Groups.Count;
        Descriptor(h,80,0,m.Partitions.Count,52);
        Descriptor(h,92,partSize,(int)extentCount,24);
        Descriptor(h,104,partSize+extentSize,m.Groups.Count,48);
        Descriptor(h,116,partSize+extentSize+groupSize,m.Devices.Count,64);
        int eIndex=0;
        for(int i=0;i<m.Partitions.Count;i++)
        {
            var p=m.Partitions[i];var row=tables.Slice(i*52,52);
            if(!names.Add(p.Name)||!groupIndex.TryGetValue(p.Group,out int g))throw new InvalidDataException("Invalid partition reference.");
            Name(row,p.Name);W32(row,36,p.Attributes);W32(row,40,(uint)eIndex);W32(row,44,(uint)p.Extents.Count);W32(row,48,(uint)g);
            ulong size=0;
            foreach(var e in p.Extents)
            {
                if(e.Sectors==0)throw new InvalidDataException("Empty extent.");
                if(e.Type==0)
                {
                    if(e.DeviceIndex>=m.Devices.Count)throw new InvalidDataException("Unknown extent device.");
                    var d=m.Devices[(int)e.DeviceIndex];
                    if(e.TargetSector<d.FirstLogicalSector||e.TargetSector>d.SizeBytes/512||e.Sectors>d.SizeBytes/512-e.TargetSector)
                        throw new InvalidDataException("Extent out of range.");
                }
                else if(e.Type!=1||e.TargetSector!=0||e.DeviceIndex!=0)throw new InvalidDataException("Unknown extent type.");
                size=checked(size+e.Sectors*512);
                var er=tables.Slice(partSize+eIndex++*24,24);
                W64(er,0,e.Sectors);W32(er,8,e.Type);W64(er,12,e.TargetSector);W32(er,20,e.DeviceIndex);
            }
            if(size!=p.SizeBytes)throw new InvalidDataException("Partition extent length mismatch.");
        }
        for(int i=0;i<m.Groups.Count;i++)
        {
            var g=m.Groups[i];var row=tables.Slice(partSize+extentSize+i*48,48);
            Name(row,g.Name);W32(row,36,g.Flags);W64(row,40,g.MaximumBytes);
        }
        for(int i=0;i<m.Devices.Count;i++)
        {
            var d=m.Devices[i];var row=tables.Slice(partSize+extentSize+groupSize+i*64,64);
            W64(row,0,d.FirstLogicalSector);W32(row,8,d.AlignmentBytes);W32(row,12,d.AlignmentOffsetBytes);
            W64(row,16,d.SizeBytes);Name(row[24..],d.Name);W32(row,60,d.Flags);
        }
        SHA256.HashData(tables).CopyTo(h[48..80]);SHA256.HashData(h).CopyTo(h[12..44]);
        return buffer;
    }
    private static void Name(Span<byte> b,string name)
    {
        if(name.Length is <1 or >36||!name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'))throw new InvalidDataException("Invalid metadata name.");
        Encoding.ASCII.GetBytes(name.AsSpan(),b[..36]);
    }
    private static void Descriptor(Span<byte> b,int p,int offset,int count,int size)
    {W32(b,p,(uint)offset);W32(b,p+4,(uint)count);W32(b,p+8,(uint)size);}
    private static void W16(Span<byte> b,int p,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b[p..],v);
    private static void W32(Span<byte> b,int p,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b[p..],v);
    private static void W64(Span<byte> b,int p,ulong v)=>BinaryPrimitives.WriteUInt64LittleEndian(b[p..],v);
}
