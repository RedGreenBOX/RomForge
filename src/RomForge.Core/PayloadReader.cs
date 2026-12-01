using System.Buffers.Binary;
using System.Text;
namespace RomForge.Core;

public sealed record PayloadInventory(ulong Version, uint MinorVersion, uint BlockSize, long DataOffset, bool PartialUpdate, IReadOnlyList<string> Partitions);
public static partial class PayloadReader
{
    // Inventory only: no signature verification or installation operations applied.
    public static PayloadInventory Read(Stream input,int maxManifestBytes=64*1024*1024,CancellationToken token=default)
    {
        var (version,offset,manifest)=ReadMetadata(input,maxManifestBytes,token);
        return ParseInventory(version,offset,manifest,token);
    }
    private static (ulong Version,long Offset,byte[] Manifest) ReadMetadata(Stream input,int maxManifestBytes,CancellationToken token)
    {
        if(!input.CanSeek || !input.CanRead || input.Position!=0 || maxManifestBytes<1)
            throw new ArgumentException("Seekable payload at position zero required.");
        token.ThrowIfCancellationRequested();
        Span<byte> h=stackalloc byte[24]; input.ReadExactly(h);
        if(!h[..4].SequenceEqual("CrAU"u8)) throw new InvalidDataException("Invalid payload magic.");
        ulong version=BinaryPrimitives.ReadUInt64BigEndian(h[4..]), len=BinaryPrimitives.ReadUInt64BigEndian(h[12..]);
        uint sig=BinaryPrimitives.ReadUInt32BigEndian(h[20..]);
        if(version!=2 || len==0 || len>(ulong)maxManifestBytes) throw new InvalidDataException("Unsupported payload header.");
        long offset=checked(24+(long)len+sig);
        if(offset>input.Length) throw new InvalidDataException("Truncated payload metadata.");
        var manifest=new byte[(int)len];
        for(int pos=0;pos<manifest.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count=Math.Min(1024*1024,manifest.Length-pos);
            input.ReadExactly(manifest.AsSpan(pos,count));pos+=count;
        }
        input.Position=offset;
        return (version,offset,manifest);
    }
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static PayloadInventory ParseInventory(ulong version,long offset,ReadOnlySpan<byte> manifest,CancellationToken token)
    {
        uint minor=0, block=4096; bool partial=false;
        bool seenBlock=false,seenMinor=false,seenPartial=false;
        var names=new List<string>(); var unique=new HashSet<string>(StringComparer.Ordinal);
        var reader=new Wire(manifest);
        while(reader.Next(out int field,out int type))
        {
            token.ThrowIfCancellationRequested();
            switch(field)
            {
                case 3 when type==0: if(seenBlock)throw new InvalidDataException("Duplicate block size.");seenBlock=true;block=checked((uint)reader.Varint()); break;
                case 12 when type==0: if(seenMinor)throw new InvalidDataException("Duplicate minor version.");seenMinor=true;minor=checked((uint)reader.Varint()); break;
                case 16 when type==0: if(seenPartial)throw new InvalidDataException("Duplicate partial flag.");seenPartial=true;partial=reader.Varint()!=0; break;
                case 13 when type==2:
                    var part=new Wire(reader.Bytes()); string? name=null;
                    while(part.Next(out int pf,out int pt))
                    {
                        token.ThrowIfCancellationRequested();
                        if(pf==1 && pt==2)
                        {
                            if(name!=null) throw new InvalidDataException("Repeated partition name.");
                            name=StrictUtf8.GetString(part.Bytes());
                        }
                        else part.Skip(pt);
                    }
                    if(string.IsNullOrEmpty(name) || name.Length>128 || !name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_') || !unique.Add(name))
                        throw new InvalidDataException("Invalid or duplicate partition name.");
                    names.Add(name); break;
                default: reader.Skip(type); break;
            }
        }
        if(block==0 || block%512!=0 || names.Count==0) throw new InvalidDataException("Invalid manifest inventory.");
        token.ThrowIfCancellationRequested();
        return new(version,minor,block,offset,partial,names.AsReadOnly());
    }
    private ref struct Wire(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining=data;
        public ulong Varint()
        {
            ulong value=0;
            for(int i=0;i<10;i++)
            {
                if(remaining.IsEmpty) throw new InvalidDataException("Truncated varint.");
                byte b=remaining[0]; remaining=remaining[1..];
                if(i==9 && b>1) throw new InvalidDataException("Varint overflow.");
                value|=(ulong)(b&127)<<(7*i);
                if((b&128)==0) return value;
            }
            throw new InvalidDataException("Invalid varint.");
        }
        public bool Next(out int field,out int type)
        {
            field=type=0; if(remaining.IsEmpty) return false;
            ulong tag=Varint(); if((tag>>3)==0 || (tag>>3)>0x1fffffff) throw new InvalidDataException("Invalid protobuf tag.");
            field=(int)(tag>>3); type=(int)(tag&7); return true;
        }
        private ReadOnlySpan<byte> Take(int n)
        {
            if(n<0 || n>remaining.Length) throw new InvalidDataException("Truncated protobuf field.");
            var result=remaining[..n]; remaining=remaining[n..]; return result;
        }
        public ReadOnlySpan<byte> Bytes()
        { ulong n=Varint(); if(n>(ulong)remaining.Length) throw new InvalidDataException("Invalid protobuf length."); return Take((int)n); }
        public void Skip(int type)
        {
            switch(type) { case 0: Varint();break; case 1:Take(8);break; case 2:Bytes();break; case 5:Take(4);break; default:throw new InvalidDataException("Unsupported protobuf wire type."); }
        }
    }
}
