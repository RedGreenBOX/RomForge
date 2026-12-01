using System.Globalization;
using System.Text;
namespace RomForge.Core;
public sealed record CpioEntry(string Path,uint Inode,uint Mode,uint Uid,uint Gid,uint Links,uint Mtime,
    uint DevMajor,uint DevMinor,uint RdevMajor,uint RdevMinor,bool Crc,byte[] Data);
/// <summary>Bounded single newc/crc archive, in-memory only. No host filesystem extraction.</summary>
public static class CpioArchive
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static IReadOnlyList<CpioEntry> Read(byte[] archive,CancellationToken token=default)
    {
        if(archive.Length>256*1024*1024)throw new InvalidDataException("CPIO size limit.");
        int pos=0;var rows=new List<CpioEntry>();var names=new HashSet<string>(StringComparer.Ordinal);
        void Pad()
        {
            while(pos%4!=0)
            {
                if(pos>=archive.Length||archive[pos++]!=0)throw new InvalidDataException("Invalid CPIO padding.");
            }
        }
        Span<uint> values=stackalloc uint[13];
        while(true)
        {
            token.ThrowIfCancellationRequested();
            if(archive.Length-pos<110||rows.Count>100000)throw new InvalidDataException("Truncated or oversized CPIO.");
            var h=archive.AsSpan(pos,110);bool crc=h[..6].SequenceEqual("070702"u8);
            if(!crc&&!h[..6].SequenceEqual("070701"u8))throw new NotSupportedException("Expected CPIO newc/crc.");
            for(int i=0;i<13;i++)
                values[i]=Hex(h.Slice(6+i*8,8));
            pos+=110;uint size=values[6],nameSize=values[11];
            if(nameSize is <2 or >4096||nameSize>(uint)(archive.Length-pos))
                throw new InvalidDataException("Invalid CPIO name length.");
            var name=archive.AsSpan(pos,(int)nameSize);
            if(name[^1]!=0||name[..^1].Contains((byte)0))throw new InvalidDataException("Invalid CPIO name.");
            string path=Utf8.GetString(name[..^1]);pos+=(int)nameSize;Pad();
            if(size>(uint)(archive.Length-pos))throw new InvalidDataException("Truncated CPIO data.");
            if(path=="TRAILER!!!")
            {
                if(size!=0||values[12]!=0||archive.AsSpan(pos).IndexOfAnyExcept((byte)0)>=0)
                    throw new NotSupportedException("Nonempty trailer or concatenated archive.");
                return rows.AsReadOnly();
            }
            if(rows.Count>=100000)throw new InvalidDataException("CPIO entry limit exceeded.");
            ValidatePath(path);
            if(!names.Add(Canonical(path)))throw new InvalidDataException("Duplicate CPIO path.");
            byte[] data=archive.AsSpan(pos,(int)size).ToArray();pos+=(int)size;Pad();
            if((crc?Sum(data,token):0)!=values[12])throw new InvalidDataException("CPIO checksum mismatch.");
            var entry=new CpioEntry(path,values[0],values[1],values[2],values[3],values[4],values[5],
                values[7],values[8],values[9],values[10],crc,data);
            Validate(entry);rows.Add(entry);
        }
    }
    public static byte[] Write(IReadOnlyList<CpioEntry> entries,int maxBytes,CancellationToken token=default)
    {
        if(maxBytes<0||maxBytes>256*1024*1024||entries.Count>100000)throw new ArgumentException("Invalid CPIO limits.");
        using var output=new MemoryStream();var names=new HashSet<string>(StringComparer.Ordinal);
        void Emit(CpioEntry e,bool trailer=false)
        {
            token.ThrowIfCancellationRequested();
            if(!trailer)
            {
                Validate(e);ValidatePath(e.Path);
                if(!names.Add(Canonical(e.Path)))throw new InvalidDataException("Duplicate CPIO path.");
            }
            byte[] name=Utf8.GetBytes(e.Path);
            if(name.Length>4095)throw new InvalidDataException("CPIO name too long.");
            uint[] values=[e.Inode,e.Mode,e.Uid,e.Gid,e.Links,e.Mtime,(uint)e.Data.Length,
                e.DevMajor,e.DevMinor,e.RdevMajor,e.RdevMinor,(uint)name.Length+1,e.Crc?Sum(e.Data,token):0];
            string header=(e.Crc?"070702":"070701")+string.Concat(values.Select(v=>v.ToString("x8",CultureInfo.InvariantCulture)));
            long alignedName=(110L+name.Length+1+3)&~3L,alignedData=((long)e.Data.Length+3)&~3L;
            if(alignedName+alignedData>maxBytes-output.Length)throw new InvalidDataException("CPIO output exceeds limit.");
            output.Write(Encoding.ASCII.GetBytes(header));output.Write(name);output.WriteByte(0);
            while(output.Length%4!=0)output.WriteByte(0);
            output.Write(e.Data);while(output.Length%4!=0)output.WriteByte(0);
        }
        foreach(var e in entries)Emit(e);
        Emit(new("TRAILER!!!",0,0,0,0,1,0,0,0,0,0,false,Array.Empty<byte>()),true);
        return output.ToArray();
    }
    internal static string Canonical(string name)=>name.StartsWith("./",StringComparison.Ordinal)?name[2..]:name;
    private static void ValidatePath(string name)
    {
        string path=Canonical(name);
        if(path==".")return;
        if(path.Length==0||path.StartsWith('/')||path.Contains('\\')||path.Any(char.IsControl)||
            path.Split('/').Any(s=>s.Length==0||s is "." or "..")||path=="TRAILER!!!")
            throw new InvalidDataException("Invalid archive path.");
    }
    private static void Validate(CpioEntry e)
    {
        uint type=e.Mode&0xf000;
        if(e.Links==0||type is not (0x1000 or 0x2000 or 0x4000 or 0x6000 or 0x8000 or 0xa000 or 0xc000))
            throw new InvalidDataException("Invalid CPIO inode type/link count.");
        if(type!=0x8000&&type!=0xa000&&e.Data.Length!=0)throw new InvalidDataException("Unexpected special-node data.");
        if(type==0xa000&&(e.Data.Length==0||e.Data.Contains((byte)0)))throw new InvalidDataException("Invalid symlink bytes.");
    }
    private static uint Hex(ReadOnlySpan<byte> bytes)
    {
        uint result=0;
        foreach(byte b in bytes)
        {
            int digit=b is >=(byte)'0' and <=(byte)'9'?b-'0':
                b is >=(byte)'a' and <=(byte)'f'?b-'a'+10:
                b is >=(byte)'A' and <=(byte)'F'?b-'A'+10:-1;
            if(digit<0)throw new InvalidDataException("Invalid CPIO numeric field.");
            result=(result<<4)|(uint)digit;
        }
        return result;
    }
    private static uint Sum(byte[] data,CancellationToken token)
    {
        uint n=0;
        for(int offset=0;offset<data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count=Math.Min(65536,data.Length-offset);
            foreach(byte b in data.AsSpan(offset,count))n=unchecked(n+b);
            offset+=count;
        }
        token.ThrowIfCancellationRequested();return n;
    }
}
