using System.Buffers;
using System.Buffers.Binary;
using System.Text;
namespace RomForge.Core;

public sealed record BootSection(string Name,long Offset,long Size);
public sealed record VendorRamdisk(string Name,uint Type,uint Offset,uint Size,IReadOnlyList<uint> BoardId);
public sealed record BootImageInfo(string Format,uint Version,uint PageSize,uint? OsVersion,string CommandLine,
    IReadOnlyList<BootSection> Sections,IReadOnlyList<VendorRamdisk> VendorRamdisks);

public static class BootImageReader
{
    // GKI-era formats only. No AVB or boot signature authentication.
    public static BootImageInfo Read(Stream image)
    {
        if(!image.CanSeek||!image.CanRead)throw new ArgumentException("Seekable boot image required.");
        if(image.Length<8)throw new InvalidDataException("Truncated boot magic.");
        var h=new byte[8];image.Position=0;image.ReadExactly(h);
        bool vendor=h.AsSpan().SequenceEqual("VNDRBOOT"u8);
        if(!vendor&&!h.AsSpan().SequenceEqual("ANDROID!"u8))throw new InvalidDataException("Invalid boot magic.");
        var prefix=new byte[vendor?2112:1580];
        if(image.Length<prefix.Length)throw new InvalidDataException("Truncated boot header.");
        image.Position=0;image.ReadExactly(prefix);
        uint version=U32(prefix,vendor?8:40);
        if(version is not (3 or 4))throw new NotSupportedException("Only boot header v3/v4 supported.");
        int headerSize=vendor?(version==4?2128:2112):(version==4?1584:1580);
        if(image.Length<headerSize)throw new InvalidDataException("Truncated version-specific boot header.");
        var b=new byte[headerSize];image.Position=0;image.ReadExactly(b);
        uint page=vendor?U32(b,12):4096;
        if(page<512||page>65536||(page&(page-1))!=0||U32(b,vendor?2096:20)!=(uint)headerSize)
            throw new InvalidDataException("Invalid boot header geometry.");
        long cursor=Align(headerSize,page);
        if(cursor>image.Length)throw new InvalidDataException("Truncated boot header page.");
        var sections=new List<BootSection>();var fragments=new List<VendorRamdisk>();
        BootSection Add(string name,uint size)
        {
            if(cursor>image.Length||size>image.Length-cursor)throw new InvalidDataException("Truncated "+name);
            var section=new BootSection(name,cursor,size);
            if(size!=0)sections.Add(section);
            cursor=checked(cursor+Align(size,page));return section;
        }
        if(!vendor)
        {
            Add("kernel",U32(b,8));Add("ramdisk",U32(b,12));
            if(version==4)Add("boot_signature",U32(b,1580));
            return new("boot",version,page,U32(b,16),Text(b.AsSpan(44,1536)),sections.AsReadOnly(),fragments.AsReadOnly());
        }
        var ramdisk=Add("vendor_ramdisk",U32(b,24));Add("dtb",U32(b,2100));
        if(version==4)
        {
            uint tableSize=U32(b,2112),count=U32(b,2116),entrySize=U32(b,2120);
            if(count>65536||tableSize>16*1024*1024||((ulong)count*entrySize!=tableSize)||
                (count!=0&&entrySize!=108))throw new InvalidDataException("Invalid vendor ramdisk table.");
            var table=Add("vendor_ramdisk_table",tableSize);Add("bootconfig",U32(b,2124));
            image.Position=table.Offset;var row=new byte[108];
            var ranges=new List<(ulong Start,ulong End)>();
            for(uint i=0;i<count;i++)
            {
                image.ReadExactly(row);uint size=U32(row,0),offset=U32(row,4),type=U32(row,8);
                if((ulong)offset+size>(ulong)ramdisk.Size||type>3)throw new InvalidDataException("Invalid vendor ramdisk fragment.");
                if(size>0)ranges.Add((offset,(ulong)offset+size));
                var board=Enumerable.Range(0,16).Select(j=>U32(row,44+4*j)).ToArray();
                fragments.Add(new(Text(row.AsSpan(12,32)),type,offset,size,Array.AsReadOnly(board)));
            }
            ulong end=0;
            foreach(var range in ranges.OrderBy(x=>x.Start))
            {if(range.Start<end)throw new InvalidDataException("Overlapping vendor ramdisk fragments.");end=range.End;}
        }
        return new("vendor_boot",version,page,null,Text(b.AsSpan(28,2048)),sections.AsReadOnly(),fragments.AsReadOnly());
    }
    public static void CopySection(Stream image,BootSection section,Stream output,long maxBytes,CancellationToken token=default)
    {
        if(!image.CanSeek||!image.CanRead||!output.CanWrite||ReferenceEquals(image,output))throw new ArgumentException("Separate streams required.");
        if(section.Offset<0||section.Size<0||section.Size>maxBytes||section.Offset>image.Length||section.Size>image.Length-section.Offset)
            throw new InvalidDataException("Invalid boot section range.");
        token.ThrowIfCancellationRequested();
        image.Position=section.Offset;long left=section.Size;
        if(left==0)return;
        int size=(int)Math.Min(left,1024*1024);
        byte[] buffer=ArrayPool<byte>.Shared.Rent(size);
        try
        {
            while(left>0){token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,size);image.ReadExactly(buffer.AsSpan(0,n));output.Write(buffer,0,n);left-=n;}
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    private static long Align(long n,uint page)=>checked((n+page-1)/page*page);
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32LittleEndian(b[p..]);
    private static string Text(ReadOnlySpan<byte> b){int n=b.IndexOf((byte)0);return Encoding.UTF8.GetString(n<0?b:b[..n]);}
}
