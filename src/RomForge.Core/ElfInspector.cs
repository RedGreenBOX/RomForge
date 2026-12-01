using System.Buffers.Binary;
namespace RomForge.Core;
public sealed record ElfInfo(int Bits,ushort Machine,string? Soname,IReadOnlyList<string> Needed);
public static class ElfInspector
{
    private readonly record struct Segment(uint Type,ulong Offset,ulong Address,ulong Size);
    private static void Set(ref ulong? field,ulong value)
    {
        if(field.HasValue&&field.Value!=value)throw new InvalidDataException("Conflicting ELF dynamic field.");
        field=value;
    }
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32LittleEndian(b[p..]);
    private static ushort U16(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt16LittleEndian(b[p..]);
    private static ulong U64(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt64LittleEndian(b[p..]);
    public static ElfInfo Read(Stream input)
    {
        if(!input.CanRead||!input.CanSeek)throw new ArgumentException("Seekable ELF required.");
        if(input.Length<52)throw new InvalidDataException("Truncated ELF header.");
        var h=new byte[64];input.Position=0;input.ReadExactly(h.AsSpan(0,52));
        if(!h.AsSpan(0,4).SequenceEqual(new byte[]{0x7f,69,76,70})||h[5]!=1||h[6]!=1||h[4] is not (1 or 2))
            throw new NotSupportedException("Expected little-endian ELF32/64.");
        bool wide=h[4]==2;
        if(wide)
        {
            if(input.Length<64)throw new InvalidDataException("Truncated ELF64 header.");
            input.ReadExactly(h.AsSpan(52,12));
        }
        ushort machine=U16(h,18),count=U16(h,wide?56:44),entrySize=U16(h,wide?54:42);
        ulong ph=wide?U64(h,32):U32(h,28),length=(ulong)input.Length;
        if(count==65535||count>4096||(count!=0&&entrySize!=(wide?56:32))||ph>length||(ulong)count*entrySize>length-ph)
            throw new InvalidDataException("Invalid ELF program header table.");
        var segments=new List<Segment>(count);
        Span<byte> b=stackalloc byte[56];
        for(int i=0;i<count;i++)
        {
            BinaryImageIO.ReadAt(input,ph+(ulong)i*entrySize,b[..entrySize],length,"ELF program header outside image.");
            var s=new Segment(U32(b,0),wide?U64(b,8):U32(b,4),wide?U64(b,16):U32(b,8),wide?U64(b,32):U32(b,16));
            if(s.Offset>length||s.Size>length-s.Offset)throw new InvalidDataException("ELF segment out of bounds.");
            segments.Add(s);
        }
        var dynamics=segments.Where(s=>s.Type==2).ToArray();
        if(dynamics.Length==0)return new(wide?64:32,machine,null,Array.Empty<string>());
        if(dynamics.Length!=1)throw new InvalidDataException("Multiple dynamic segments.");
        var dyn=dynamics[0];int width=wide?16:8;
        if(dyn.Size%(ulong)width!=0||dyn.Size>16*1024*1024)throw new InvalidDataException("Invalid ELF dynamic table.");
        ulong? str=null,size=null,soname=null;var needed=new List<ulong>();bool terminated=false;
        input.Position=(long)dyn.Offset;byte[] row=new byte[width];
        for(ulong i=0;i<dyn.Size;i+=(ulong)width)
        {
            input.ReadExactly(row);ulong tag=wide?U64(row,0):U32(row,0),value=wide?U64(row,8):U32(row,4);
            if(tag==0){terminated=true;break;}
            switch(tag){case 1:if(needed.Count>=65536)throw new InvalidDataException("Too many dependencies.");needed.Add(value);break;case 5:Set(ref str,value);break;case 10:Set(ref size,value);break;case 14:Set(ref soname,value);break;}
        }
        if(!terminated)throw new InvalidDataException("Unterminated ELF dynamic table.");
        if(needed.Count==0&&soname==null)return new(wide?64:32,machine,null,Array.Empty<string>());
        if(str==null||size==null||size==0||size>32*1024*1024)throw new InvalidDataException("Invalid ELF string table.");
        var loads=segments.Where(s=>s.Type==1&&str.Value>=s.Address&&str.Value-s.Address<=s.Size&&size.Value<=s.Size-(str.Value-s.Address)).ToArray();
        if(loads.Length!=1)throw new InvalidDataException("Unmapped or ambiguous ELF string table.");
        byte[] table=new byte[(int)size.Value];input.Position=(long)(loads[0].Offset+str.Value-loads[0].Address);input.ReadExactly(table);
        var names=new ElfStringTable(table,4096);
        return new(wide?64:32,machine,soname.HasValue?names.Get(soname.Value):null,needed.Select(n=>names.Get(n)).ToArray());
    }
}
