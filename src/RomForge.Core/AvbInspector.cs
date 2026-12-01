using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;
public sealed record AvbDescriptorInfo(ulong Tag,string Kind,string? Partition,ulong? ImageBytes,uint? Flags,uint? RollbackLocation);
public sealed record AvbInventory(ulong Offset,ulong VbmetaBytes,ulong? OriginalBytes,uint RequiredMajor,uint RequiredMinor,uint Algorithm,
    ulong RollbackIndex,uint RollbackLocation,uint Flags,string Release,string DigestStatus,string SignatureStatus,
    IReadOnlyList<AvbDescriptorInfo> Descriptors);
/// <summary>Read-only AVB metadata inventory. Embedded digests do not authenticate the signer.</summary>
public static class AvbInspector
{
    public static AvbInventory Read(Stream image)=>Read(image,default);
    public static AvbInventory Read(Stream image,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!image.CanRead||!image.CanSeek)throw new ArgumentException("Seekable raw image required.");
        ulong length=(ulong)image.Length,offset=0,available=length;ulong? original=null;
        Span<byte> footer=stackalloc byte[64];
        if(length>=64)
        {
            At(image,length-64,footer,length);
            if(footer[..4].SequenceEqual("AVBf"u8))
            {
                if(U32(footer,4)!=1||U32(footer,8)!=0)throw new NotSupportedException("Unsupported AVB footer version.");
                original=U64(footer,12);offset=U64(footer,20);available=U64(footer,28);
                if(original>offset||offset>length-64||available>length-64-offset)
                    throw new InvalidDataException("Invalid AVB footer bounds.");
            }
        }
        if(available<256)throw new InvalidDataException("Truncated VBMeta header.");
        byte[] header=new byte[256];At(image,offset,header,length);
        if(!header.AsSpan(0,4).SequenceEqual("AVB0"u8))throw new InvalidDataException("Missing AVB0 header.");
        uint major=U32(header,4),minor=U32(header,8),algorithm=U32(header,28),flags=U32(header,120);
        if(major!=1)throw new NotSupportedException("Unsupported AVB major version.");
        ulong auth=U64(header,12),aux=U64(header,20);
        if(auth%64!=0||aux%64!=0||auth>16*1024*1024||aux>16*1024*1024||
            auth>available-256||aux>available-256-auth)throw new InvalidDataException("Invalid AVB block size.");
        ulong bytes=256+auth+aux;
        if(original!=null&&bytes!=available)throw new InvalidDataException("Footer VBMeta size mismatch.");
        byte[] a=new byte[(int)auth],b=new byte[(int)aux];
        ReadBlock(image,offset+256,a,length,token);ReadBlock(image,offset+256+auth,b,length,token);
        var hash=Slice(a,U64(header,32),U64(header,40));
        var signature=Slice(a,U64(header,48),U64(header,56));
        var key=Slice(b,U64(header,64),U64(header,72));
        _=Slice(b,U64(header,80),U64(header,88));
        var descriptors=Slice(b,U64(header,96),U64(header,104));
        Disjoint((U64(header,32),U64(header,40)),(U64(header,48),U64(header,56)));
        Disjoint((U64(header,64),U64(header,72)),(U64(header,80),U64(header,88)),(U64(header,96),U64(header,104)));
        string digestStatus="unsupported-algorithm";
        if(algorithm==0)
        {
            if(auth!=0||hash.Length!=0||signature.Length!=0||key.Length!=0)throw new InvalidDataException("Invalid unsigned VBMeta.");
            digestStatus="unsigned";
        }
        else if(algorithm is >=1 and <=6)
        {
            int expectedHash=algorithm<=3?32:64;
            int expectedSignature=algorithm switch {1 or 4=>256,2 or 5=>512,_=>1024};
            if(hash.Length!=expectedHash||signature.Length!=expectedSignature||key.Length==0)
                throw new InvalidDataException("Invalid AVB authentication fields.");
            using var h=IncrementalHash.CreateHash(algorithm<=3?HashAlgorithmName.SHA256:HashAlgorithmName.SHA512);
            h.AppendData(header);
            for(int i=0;i<b.Length;)
            {
                token.ThrowIfCancellationRequested();int count=Math.Min(1024*1024,b.Length-i);
                h.AppendData(b,i,count);i+=count;
            }
            digestStatus=CryptographicOperations.FixedTimeEquals(h.GetHashAndReset(),hash)?"embedded-digest-matches":"embedded-digest-mismatch";
        }
        var list=new List<AvbDescriptorInfo>();int pos=0;
        while(pos<descriptors.Length)
        {
            token.ThrowIfCancellationRequested();
            if(list.Count>=65536||descriptors.Length-pos<16)throw new InvalidDataException("Invalid AVB descriptor table.");
            var tail=descriptors[pos..];ulong tag=U64(tail,0),following=U64(tail,8);
            if(following%8!=0||following>(ulong)(tail.Length-16))throw new InvalidDataException("Invalid descriptor bounds.");
            int size=16+(int)following;var entry=tail[..size];pos+=size;
            string kind=tag switch {0=>"property",1=>"hashtree",2=>"hash",3=>"kernel-cmdline",4=>"chain",_=>"unknown"};
            string? partition=null;ulong? imageBytes=null;uint? descriptorFlags=null,rollback=null;
            if(tag==2)
            {
                if(size<132)throw new InvalidDataException("Truncated hash descriptor.");
                imageBytes=U64(entry,16);descriptorFlags=U32(entry,68);
                partition=Name(entry,132,U32(entry,56),U32(entry,60),U32(entry,64));
            }
            else if(tag==1)
            {
                if(size<180)throw new InvalidDataException("Truncated hashtree descriptor.");
                imageBytes=U64(entry,20);descriptorFlags=U32(entry,116);
                partition=Name(entry,180,U32(entry,104),U32(entry,108),U32(entry,112));
            }
            else if(tag==4)
            {
                if(size<92)throw new InvalidDataException("Truncated chain descriptor.");
                rollback=U32(entry,16);descriptorFlags=U32(entry,28);
                partition=Name(entry,92,U32(entry,20),U32(entry,24),0);
            }
            list.Add(new(tag,kind,partition,imageBytes,descriptorFlags,rollback));
        }
        token.ThrowIfCancellationRequested();
        int zero=Array.IndexOf(header,(byte)0,128,48);
        string release=Encoding.UTF8.GetString(header,128,zero<0?48:zero-128);
        return new(offset,bytes,original,major,minor,algorithm,U64(header,112),U32(header,124),flags,release,digestStatus,"not-verified",list.AsReadOnly());
    }
    private static string Name(ReadOnlySpan<byte> entry,int start,uint n,uint a,uint b)
    {
        if(n==0||n>128||(ulong)n+a+b>(ulong)(entry.Length-start))throw new InvalidDataException("Invalid descriptor fields.");
        return PartitionName(entry.Slice(start,(int)n));
    }
    internal static string PartitionName(ReadOnlySpan<byte> name)
    {
        if(name.Length is <1 or >128)throw new InvalidDataException("Invalid AVB partition name length.");
        foreach(byte b in name)
            if(b is not (>=65 and <=90 or >=97 and <=122 or >=48 and <=57 or 95))
                throw new InvalidDataException("Invalid AVB partition name.");
        return Encoding.ASCII.GetString(name);
    }
    private static void ReadBlock(Stream image,ulong offset,byte[] bytes,ulong limit,CancellationToken token)
    {
        for(int i=0;i<bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count=Math.Min(1024*1024,bytes.Length-i);
            At(image,offset+(uint)i,bytes.AsSpan(i,count),limit);i+=count;
        }
    }
    private static void Disjoint(params (ulong Offset,ulong Size)[] fields)
    {
        ulong end=0;
        foreach(var field in fields.Where(f=>f.Size!=0).OrderBy(f=>f.Offset))
        {
            if(field.Offset<end)throw new InvalidDataException("Overlapping AVB fields.");
            end=checked(field.Offset+field.Size);
        }
    }
    private static ReadOnlySpan<byte> Slice(byte[] b,ulong offset,ulong size)
    {
        if(offset>(ulong)b.Length||size>(ulong)b.Length-offset)throw new InvalidDataException("Invalid AVB field range.");
        return b.AsSpan((int)offset,(int)size);
    }
    private static void At(Stream s,ulong pos,Span<byte> output,ulong limit)
    {
        BinaryImageIO.ReadAt(s,pos,output,limit,"AVB read outside image.");
    }
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32BigEndian(b[p..]);
    private static ulong U64(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt64BigEndian(b[p..]);
}
