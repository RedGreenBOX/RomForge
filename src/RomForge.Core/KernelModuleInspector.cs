using System.Buffers.Binary;
using System.Text;
namespace RomForge.Core;
public sealed record KernelModuleInfo(int Bits,ushort Machine,string? Vermagic,string? Name,
    IReadOnlyList<string> Depends,bool ModversionsPresent,bool SignatureMarkerPresent);

/// <summary>Bounded read-only ELF relocatable module metadata; not a module ABI or signature verifier.</summary>
public static class KernelModuleInspector
{
    private sealed record Section(uint Name,uint Type,ulong Offset,ulong Size);
    public static KernelModuleInfo Read(Stream file,CancellationToken token=default)
    {
        if(!file.CanRead||!file.CanSeek||file.Length<52)throw new InvalidDataException("Truncated module.");
        byte[] header=new byte[64];file.Position=0;file.ReadExactly(header.AsSpan(0,52));
        if(!header.AsSpan(0,4).SequenceEqual(new byte[]{127,69,76,70})||header[5]!=1||header[6]!=1||
            header[4] is not (1 or 2)||U16(header,16)!=1)
            throw new NotSupportedException("Expected raw little-endian ELF relocatable module.");
        bool wide=header[4]==2;
        if(wide)file.ReadExactly(header.AsSpan(52,12));
        ulong offset=wide?U64(header,40):U32(header,32);
        int width=U16(header,wide?58:46),count=U16(header,wide?60:48),names=U16(header,wide?62:50);
        if(width!=(wide?64:40)||count is <1 or >8192||names<=0||names>=count||
            offset>(ulong)file.Length||(ulong)(width*count)>(ulong)file.Length-offset)
            throw new NotSupportedException("Unsupported section table geometry.");
        var sections=new List<Section>();byte[] row=new byte[width];
        file.Position=(long)offset;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();file.ReadExactly(row);
            var s=new Section(U32(row,0),U32(row,4),wide?U64(row,24):U32(row,16),wide?U64(row,32):U32(row,20));
            if(s.Type!=8&&(s.Offset>(ulong)file.Length||s.Size>(ulong)file.Length-s.Offset))
                throw new InvalidDataException("Module section outside file.");
            sections.Add(s);
        }
        byte[] Load(Section s,int max)
        {
            if(s.Type==8||s.Size>(ulong)max)throw new NotSupportedException("Unsupported section size or type.");
            byte[] b=new byte[(int)s.Size];file.Position=(long)s.Offset;file.ReadExactly(b);return b;
        }
        if(sections[names].Type!=3)throw new InvalidDataException("Missing section string table.");
        byte[] strings=Load(sections[names],4*1024*1024);
        string Name(uint start)
        {
            if(start>=strings.Length)throw new InvalidDataException("Invalid section name.");
            int end=Array.IndexOf(strings,(byte)0,(int)start);
            if(end<0||end-start>1024)throw new InvalidDataException("Unterminated section name.");
            return Encoding.ASCII.GetString(strings,(int)start,end-(int)start);
        }
        var sectionsNamed=sections.Select(s=>(Section:s,Name:Name(s.Name))).ToArray();
        var info=sectionsNamed.Where(s=>s.Name==".modinfo").ToArray();
        if(info.Length!=1)throw new NotSupportedException("Unique .modinfo section required.");
        byte[] raw=Load(info[0].Section,1024*1024);
        if(raw.Length==0||raw[^1]!=0)throw new InvalidDataException("Unterminated modinfo.");
        var values=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(string field in new UTF8Encoding(false,true).GetString(raw).Split('\0',StringSplitOptions.RemoveEmptyEntries))
        {
            int eq=field.IndexOf('=');if(eq<=0)continue;
            string key=field[..eq],value=field[(eq+1)..];
            if(key is not ("vermagic" or "name" or "depends"))continue;
            if(value.Length>16384||value.Any(char.IsControl)||!values.TryAdd(key,value))
                throw new InvalidDataException("Ambiguous module metadata.");
        }
        byte[] marker="~Module signature appended!\n"u8.ToArray(),tail=new byte[marker.Length];
        bool signature=false;
        if(file.Length>=tail.Length){file.Position=file.Length-tail.Length;file.ReadExactly(tail);signature=tail.AsSpan().SequenceEqual(marker);}
        return new(wide?64:32,U16(header,18),values.GetValueOrDefault("vermagic"),values.GetValueOrDefault("name"),
            (values.GetValueOrDefault("depends")??"").Split(',',StringSplitOptions.RemoveEmptyEntries),
            sectionsNamed.Any(s=>s.Name is "__versions" or "__version_ext_crcs" or "__version_ext_names"),signature);
    }
    private static ushort U16(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt16LittleEndian(b[p..]);
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32LittleEndian(b[p..]);
    private static ulong U64(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt64LittleEndian(b[p..]);
}
