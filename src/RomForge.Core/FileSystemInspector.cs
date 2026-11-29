using System.Buffers.Binary;
using System.Text;

namespace RomForge.Core;

public sealed record FileSystemInfo(string Format,uint BlockSize,ulong BlockCount,ulong FileSystemBytes,
    ulong InodeCount,string VolumeName,string UuidHex,uint CompatibleFeatures,uint IncompatibleFeatures,
    uint? ReadOnlyFeatures,ulong? RootNid,uint? MetadataBlock,ushort? CompressionAlgorithms,
    ushort? ExtraDevices);

/// <summary>Read-only superblock inspection. Header metadata is not a full filesystem integrity check.</summary>
public static class FileSystemInspector
{
    public static FileSystemInfo Read(Stream image)
    {
        if(!image.CanRead||!image.CanSeek)throw new ArgumentException("Seekable readable raw image required.");
        var h=new byte[1024];ReadAt(image,1024,h,(ulong)image.Length);
        if(U32(h,0)==0xe0f5e1e2)
        {
            uint compat=U32(h,8),incompat=U32(h,80);
            if(h[12] is <9 or >16)throw new InvalidDataException("Invalid EROFS block size.");
            uint block=1u<<h[12];ulong blocks=U32(h,36);ulong root=U16(h,14);
            if((incompat&0x80)!=0)
            {
                if(h[13]<1)throw new InvalidDataException("Missing EROFS 48-bit extension.");
                root=U64(h,112);if(root!=0)blocks|=(ulong)U16(h,14)<<32;
                else root=U16(h,14);
            }
            ulong size=ValidateSize(image,blocks,block);
            uint metadata=U32(h,40);
            if(metadata>=blocks)throw new InvalidDataException("Invalid EROFS metadata address.");
            return new("EROFS",block,blocks,size,U64(h,16),Label(h.AsSpan(64,16)),Convert.ToHexStringLower(h.AsSpan(48,16)),
                compat,incompat,null,root,metadata,(incompat&2)!=0?U16(h,84):null,U16(h,86));
        }
        if(U16(h,56)==0xef53)
        {
            uint log=U32(h,24),compat=U32(h,92),incompat=U32(h,96),ro=U32(h,100);
            if(log>6)throw new InvalidDataException("Invalid EXT block size.");
            uint block=1024u<<(int)log;ulong blocks=U32(h,4);
            if((incompat&0x80)!=0)blocks|=(ulong)U32(h,336)<<32;
            ulong size=ValidateSize(image,blocks,block);
            uint inodeCount=U32(h,0),perGroup=U32(h,40),blocksPerGroup=U32(h,32);
            uint inodeSize=U32(h,76)==0?128u:U16(h,88);
            if(inodeCount<2||perGroup==0||blocksPerGroup==0||inodeSize<128||inodeSize>block||
                (inodeSize&(inodeSize-1))!=0)throw new InvalidDataException("Invalid EXT inode geometry.");
            return new("EXT",block,blocks,size,inodeCount,Label(h.AsSpan(120,16)),Convert.ToHexStringLower(h.AsSpan(104,16)),
                compat,incompat,ro,null,null,null,null);
        }
        throw new NotSupportedException("Expected raw EROFS or EXT2/3/4.");
    }
    private static ulong ValidateSize(Stream stream,ulong blocks,uint block)
    {
        if(blocks==0||blocks>(ulong)stream.Length/block||blocks*block<2048)
            throw new InvalidDataException("Filesystem size exceeds image or is invalid.");
        return blocks*block;
    }
    internal static void ReadAt(Stream image,ulong offset,Span<byte> buffer,ulong limit)
    {
        if(offset>limit||(ulong)buffer.Length>limit-offset||offset>long.MaxValue)
            throw new InvalidDataException("Filesystem range outside image.");
        image.Position=(long)offset;image.ReadExactly(buffer);
    }
    internal static ushort U16(ReadOnlySpan<byte> b,int i)=>BinaryPrimitives.ReadUInt16LittleEndian(b[i..]);
    internal static uint U32(ReadOnlySpan<byte> b,int i)=>BinaryPrimitives.ReadUInt32LittleEndian(b[i..]);
    internal static ulong U64(ReadOnlySpan<byte> b,int i)=>BinaryPrimitives.ReadUInt64LittleEndian(b[i..]);
    private static string Label(ReadOnlySpan<byte> b)
    {int end=b.IndexOf((byte)0);return Encoding.UTF8.GetString(end<0?b:b[..end]);}
}
