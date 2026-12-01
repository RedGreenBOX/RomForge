using System.Buffers.Binary;
namespace RomForge.Core;
public sealed record ElfSymbolInventory(IReadOnlyList<string> Required,IReadOnlyList<string> Exported,bool VersionSectionsPresent);
public sealed record ElfSymbolFinding(int Workspace,string Consumer,string Symbol,string Status);
public sealed record ElfSymbolReport(int ParsedFiles,int UnsupportedFiles,long RequiredNames,long CandidateNames,
    IReadOnlyList<ElfSymbolFinding> Findings,bool AbiVerified);
/// <summary>Section-based dynamic symbol names. Symbol versions, type ABI, relocation and namespaces not resolved.</summary>
public static class ElfSymbolReader
{
    private readonly record struct Section(uint Type,ulong Offset,ulong Size,uint Link,ulong Entry);
    public static ElfSymbolInventory Read(Stream f,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(!f.CanRead||!f.CanSeek||f.Length<52)throw new InvalidDataException("Truncated or nonseekable ELF.");
        byte[] h=new byte[64];f.Position=0;f.ReadExactly(h.AsSpan(0,52));
        if(!h.AsSpan(0,4).SequenceEqual(new byte[]{127,69,76,70})||h[5]!=1||h[6]!=1||h[4] is not (1 or 2)||U16(h,16) is not (2 or 3))
            throw new NotSupportedException("Expected little-endian executable/shared ELF.");
        bool wide=h[4]==2;
        if(wide)
        {
            if(f.Length<64)throw new InvalidDataException("Truncated ELF64 header.");
            f.ReadExactly(h.AsSpan(52,12));
        }
        ulong off=wide?U64(h,40):U32(h,32);
        int width=U16(h,wide?58:46),count=U16(h,wide?60:48);
        if(count is <1 or >8192||width!=(wide?64:40)||off>(ulong)f.Length||(ulong)(width*count)>(ulong)f.Length-off)
            throw new NotSupportedException("Missing or unsupported ELF section headers.");
        var sections=new List<Section>(count);byte[] row=new byte[width];f.Position=(long)off;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();f.ReadExactly(row);
            var s=new Section(U32(row,4),wide?U64(row,24):U32(row,16),wide?U64(row,32):U32(row,20),
                U32(row,wide?40:24),wide?U64(row,56):U32(row,36));
            if(s.Type!=8&&(s.Offset>(ulong)f.Length||s.Size>(ulong)f.Length-s.Offset))throw new InvalidDataException("ELF section bounds.");
            sections.Add(s);
        }
        var dyn=sections.Where(s=>s.Type==11).ToArray();
        if(dyn.Length!=1||dyn[0].Link>=sections.Count||sections[(int)dyn[0].Link].Type!=3)
            throw new NotSupportedException("Unique dynamic symbol and string tables required.");
        var table=dyn[0];var strings=sections[(int)table.Link];int symbolSize=wide?24:16;
        if(table.Entry!=(ulong)symbolSize||table.Size%(ulong)symbolSize!=0||table.Size/(ulong)symbolSize>500000||strings.Size>32*1024*1024)
            throw new NotSupportedException("Dynamic symbol limit.");
        byte[] text=new byte[(int)strings.Size];f.Position=(long)strings.Offset;f.ReadExactly(text);
        var names=new ElfStringTable(text,4096);
        var required=new HashSet<string>(StringComparer.Ordinal);var exported=new HashSet<string>(StringComparer.Ordinal);
        byte[] symbol=new byte[symbolSize];f.Position=(long)table.Offset;
        for(ulong i=0;i<table.Size;i+=(uint)symbolSize)
        {
            token.ThrowIfCancellationRequested();f.ReadExactly(symbol);
            uint name=U32(symbol,0);int binding=symbol[wide?4:12]>>4,visibility=symbol[wide?5:13]&3;
            ushort section=U16(symbol,wide?6:14);
            if(section==0xffff)throw new NotSupportedException("Extended symbol section index.");
            if(name==0||binding is not (1 or 2 or 10)||visibility is 1 or 2||section==0&&binding!=1)continue;
            string n=names.Get(name,allowEmpty:true);
            if(n.Length==0)continue;
            (section==0?required:exported).Add(n);
        }
        return new(required.Order(StringComparer.Ordinal).ToArray(),exported.Order(StringComparer.Ordinal).ToArray(),
            sections.Any(s=>s.Type is 0x6ffffffd or 0x6ffffffe or 0x6fffffff));
    }
    private static ushort U16(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt16LittleEndian(b[p..]);
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32LittleEndian(b[p..]);
    private static ulong U64(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt64LittleEndian(b[p..]);
}
